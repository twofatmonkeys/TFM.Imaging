"""PNG fixtures.

Crafted fixtures are written by the small PNG writer below, which lets each case choose its filter
types, IDAT split, chunk order and damage. Their expected pixels come from the source samples the
writer was given. A few are written by Pillow, to cover a real encoder's choices; their expected
pixels also come from the source samples.

PngSuite (http://www.schaik.com/pngsuite/, see png/pngsuite/LICENCE.txt) is downloaded and its
expected pixels are computed by the reference decoder below (zlib, unfiltering and Adam7 in pure
Python), not by Pillow. The reference decoder is also run over every crafted fixture as a check on
the writer.

The manifest records, per file, the outcome ("decoded", "corrupt", "unsupported" or "limit") and
for decoded files what TFM.Imaging must produce: colour model, bits per component, whether an alpha
plane remains, the colour key, whether the IDAT stream is handed back encoded, and the SHA-256 of
the canonical RGBA8 rendering (grey replicated, palette looked up, alpha from tRNS or the alpha
channel, 16-bit samples reduced to their high byte).
"""
import io
import os
import struct
import sys
import urllib.request
import zipfile
import zlib

from PIL import Image

from common import HERE, alpha_ramp, lcg, photo_rgb, sha256, write_bytes, write_manifest

FOLDER = "png"
SUITE_URL = "http://www.schaik.com/pngsuite/PngSuite-2017jul19.zip"
SIGNATURE = b"\x89PNG\r\n\x1a\n"

GREY, RGB, PALETTE, GREY_ALPHA, RGBA = 0, 2, 3, 4, 6
CHANNELS = {GREY: 1, RGB: 3, PALETTE: 1, GREY_ALPHA: 2, RGBA: 4}

# Adam7: first column, first row, column step, row step of each pass.
ADAM7 = [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)]

W, H = 19, 13


# ---------------------------------------------------------------------------------------------
# Writer
# ---------------------------------------------------------------------------------------------

def chunk(kind, payload):
    kind = kind.encode("ascii") if isinstance(kind, str) else kind
    return struct.pack(">I", len(payload)) + kind + payload + struct.pack(">I", zlib.crc32(kind + payload) & 0xFFFFFFFF)


def ihdr(width, height, depth, colour_type, interlace=0, compression=0, filter_method=0):
    return struct.pack(">IIBBBBB", width, height, depth, colour_type, compression, filter_method, interlace)


def pack_row(samples, depth):
    if depth == 8:
        return bytes(samples)
    if depth == 16:
        return b"".join(s.to_bytes(2, "big") for s in samples)
    out = bytearray((len(samples) * depth + 7) // 8)
    for i, s in enumerate(samples):
        bit = i * depth
        out[bit >> 3] |= s << (8 - depth - (bit & 7))
    return bytes(out)


def paeth(a, b, c):
    p = a + b - c
    pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
    if pa <= pb and pa <= pc:
        return a
    return b if pb <= pc else c


def filter_row(kind, raw, prev, bpp):
    out = bytearray(len(raw))
    for i in range(len(raw)):
        a = raw[i - bpp] if i >= bpp else 0
        b = prev[i] if prev is not None else 0
        c = prev[i - bpp] if prev is not None and i >= bpp else 0
        predicted = (0, a, b, (a + b) // 2, paeth(a, b, c))[kind]
        out[i] = (raw[i] - predicted) & 0xFF
    return bytes([kind]) + bytes(out)


def cycle(row):
    return row % 5


def raw_image(width, height, colour_type, depth, pixels, interlace=False, filters=cycle):
    """The filtered, uncompressed image data. pixels[y][x] is a tuple of samples."""
    bpp = max(1, CHANNELS[colour_type] * depth // 8)
    out = bytearray()
    row_number = 0
    passes = ADAM7 if interlace else [(0, 0, 1, 1)]
    for x0, y0, dx, dy in passes:
        xs = range(x0, width, dx)
        ys = range(y0, height, dy)
        if not xs or not ys:
            continue
        prev = None
        for y in ys:
            raw = pack_row([s for x in xs for s in pixels[y][x]], depth)
            out += filter_row(filters(row_number), raw, prev, bpp)
            prev = raw
            row_number += 1
    return bytes(out)


def split(data, sizes):
    """Cuts data into IDAT payloads of the given sizes, the last taking whatever remains."""
    parts, at = [], 0
    for size in sizes:
        parts.append(data[at:at + size])
        at += size
    parts.append(data[at:])
    return parts


def build_png(width, height, colour_type, depth, pixels, interlace=False, filters=cycle, plte=None, trns=None,
              before=(), after=(), idat_sizes=(), level=9, iend=True, zdata=None):
    if zdata is None:
        zdata = zlib.compress(raw_image(width, height, colour_type, depth, pixels, interlace, filters), level)
    chunks = [chunk("IHDR", ihdr(width, height, depth, colour_type, 1 if interlace else 0))]
    chunks += list(before)
    if plte is not None:
        chunks.append(chunk("PLTE", plte))
    if trns is not None:
        chunks.append(chunk("tRNS", trns))
    chunks += [chunk("IDAT", part) for part in split(zdata, idat_sizes)]
    chunks += list(after)
    if iend:
        chunks.append(chunk("IEND", b""))
    return SIGNATURE + b"".join(chunks)


# ---------------------------------------------------------------------------------------------
# Expected results: how TFM.Imaging maps a PNG, and the canonical RGBA8 of the result
# ---------------------------------------------------------------------------------------------

def expectation(width, height, colour_type, depth, pixels, plte=None, trns=None, interlace=False):
    """What the decoder must return for this image, following the mapping in PngDecoder."""
    alpha_kind, key, key16, table = None, None, None, None
    entries = 0
    if colour_type == GREY:
        colour, bpc = "Grey", 8 if depth == 16 else depth
        if trns is not None and len(trns) == 2:
            v = int.from_bytes(trns, "big")
            if depth == 16:
                alpha_kind, key16 = "key16", (v,)
            elif v < 1 << depth:
                key = [v, v]
    elif colour_type == RGB:
        colour, bpc = "Rgb", 8
        if trns is not None and len(trns) == 6:
            r, g, b = struct.unpack(">HHH", trns)
            if depth == 16:
                alpha_kind, key16 = "key16", (r, g, b)
            elif max(r, g, b) <= 255:
                key = [r, r, g, g, b, b]
    elif colour_type == PALETTE:
        colour, bpc = "Indexed", depth
        entries = min(len(plte) // 3, 1 << depth)
        t = (trns or b"")[:entries]
        zeros = [i for i, a in enumerate(t) if a == 0]
        partial = [a for a in t if 0 < a < 255]
        if not partial and len(zeros) == 1:
            key = [zeros[0], zeros[0]]
        elif partial or len(zeros) > 1:
            alpha_kind = "palette"
            table = list(t) + [255] * (256 - len(t))
    else:
        colour, bpc = ("Grey" if colour_type == GREY_ALPHA else "Rgb"), 8
        alpha_kind = "channel"

    shift = 8 if depth == 16 else 0
    grey_max = (1 << depth) - 1
    rgba = bytearray()
    alphas = []
    for y in range(height):
        for x in range(width):
            s = pixels[y][x]
            if colour_type in (GREY, GREY_ALPHA):
                g = s[0] >> 8 if depth == 16 else s[0] * 255 // grey_max
                rgb = (g, g, g)
            elif colour_type == PALETTE:
                i = s[0]
                rgb = tuple(plte[3 * i:3 * i + 3]) if i < entries else (0, 0, 0)
            else:
                rgb = tuple(v >> shift for v in s[:3])

            if alpha_kind == "channel":
                a = s[-1] >> shift
            elif alpha_kind == "key16":
                a = 0 if tuple(s[:len(key16)]) == key16 else 255
            elif alpha_kind == "palette":
                a = table[s[0]]
            elif key is not None:
                a = 0 if all(s[c] == key[2 * c] for c in range(len(s))) else 255
            else:
                a = 255
            alphas.append(a)
            rgba += bytes(rgb) + bytes([a])

    has_alpha = alpha_kind is not None and any(a != 255 for a in alphas)
    encoded = not interlace and depth <= 8 and colour_type in (GREY, RGB, PALETTE) and alpha_kind is None
    return {
        "outcome": "decoded", "width": width, "height": height, "colour": colour, "bitsPerComponent": bpc,
        "hasAlpha": has_alpha, "colourKey": key if alpha_kind is None else None, "encoded": encoded,
        "rgbaSha256": sha256(bytes(rgba)),
    }


# ---------------------------------------------------------------------------------------------
# Reference decoder, independent of Pillow and of TFM.Imaging
# ---------------------------------------------------------------------------------------------

def read_chunks(data):
    if data[:8] != SIGNATURE:
        raise ValueError("signature")
    pos, out = 8, []
    while pos + 12 <= len(data):
        length, kind = struct.unpack(">I4s", data[pos:pos + 8])
        out.append((kind.decode("latin-1"), data[pos + 8:pos + 8 + length]))
        pos += 12 + length
        if kind == b"IEND":
            break
    return out


def unfilter(kind, line, prev, bpp):
    out = bytearray(len(line))
    for i in range(len(line)):
        a = out[i - bpp] if i >= bpp else 0
        b = prev[i] if prev is not None else 0
        c = prev[i - bpp] if prev is not None and i >= bpp else 0
        if kind > 4:
            raise ValueError("filter type")
        predicted = (0, a, b, (a + b) // 2, paeth(a, b, c))[kind]
        out[i] = (line[i] + predicted) & 0xFF
    return bytes(out)


def unpack_row(raw, count, depth):
    if depth == 8:
        return list(raw[:count])
    if depth == 16:
        return [int.from_bytes(raw[2 * i:2 * i + 2], "big") for i in range(count)]
    mask = (1 << depth) - 1
    return [(raw[(i * depth) >> 3] >> (8 - depth - ((i * depth) & 7))) & mask for i in range(count)]


def reference_decode(data):
    """Returns (width, height, colour type, depth, interlaced, pixels, PLTE, tRNS, pHYs, eXIf)."""
    chunks = read_chunks(data)
    width, height, depth, colour_type, _, _, interlace = struct.unpack(">IIBBBBB", chunks[0][1])
    first = {}
    for kind, payload in chunks:
        first.setdefault(kind, payload)
    idat = b"".join(p for k, p in chunks if k == "IDAT")
    inflater = zlib.decompressobj()
    raw = inflater.decompress(idat)

    channels = CHANNELS[colour_type]
    bpp = max(1, channels * depth // 8)
    pixels = [[None] * width for _ in range(height)]
    passes = ADAM7 if interlace else [(0, 0, 1, 1)]
    at = 0
    for x0, y0, dx, dy in passes:
        xs = range(x0, width, dx)
        ys = range(y0, height, dy)
        if not xs or not ys:
            continue
        row_bytes = (len(xs) * channels * depth + 7) // 8
        prev = None
        for y in ys:
            line = unfilter(raw[at], raw[at + 1:at + 1 + row_bytes], prev, bpp)
            if len(line) < row_bytes:
                raise ValueError("short")
            at += 1 + row_bytes
            samples = unpack_row(line, len(xs) * channels, depth)
            for i, x in enumerate(xs):
                pixels[y][x] = tuple(samples[i * channels:(i + 1) * channels])
            prev = line
    return (width, height, colour_type, depth, bool(interlace), pixels, first.get("PLTE"), first.get("tRNS"),
            first.get("pHYs"), first.get("eXIf"))


def phys_expectation(payload):
    x, y, unit = struct.unpack(">IIB", payload)
    if x == 0 or y == 0 or unit > 1:
        return None
    return [x / 100, y / 100, "PixelsPerCentimetre"] if unit == 1 else [x, y, "AspectRatio"]


# ---------------------------------------------------------------------------------------------
# Source images
# ---------------------------------------------------------------------------------------------

def source(colour_type, depth, width=W, height=H, seed=7, palette_size=None):
    """Deterministic samples with gradients, noise and hard edges, so every filter has work to do.
    16-bit samples vary in their low byte independently of the high byte."""
    noise = lcg(seed + colour_type * 31 + depth)
    channels = CHANNELS[colour_type]
    top = (palette_size or (1 << depth)) - 1 if colour_type == PALETTE else (1 << depth) - 1
    pixels = []
    for y in range(height):
        row = []
        for x in range(width):
            samples = []
            for c in range(channels):
                n = next(noise)
                if colour_type in (GREY_ALPHA, RGBA) and c == channels - 1:
                    # Alpha: fully transparent and fully opaque runs as well as partial values.
                    v = 0 if x < 3 else top if x > width - 4 else (x * top // max(1, width - 1) + n) % (top + 1)
                elif depth == 16:
                    v = ((x * 9000 + y * 4000 + c * 20000) + (n << 4)) % 65536
                elif colour_type == PALETTE:
                    v = (x + y * 3 + (n & 3)) % (top + 1)
                else:
                    v = (x * (top + 1) // max(1, width) + y * 5 + c * 7 + (n & 7 if depth == 8 else n & 1)) % (top + 1)
                samples.append(v)
            row.append(tuple(samples))
        pixels.append(row)
    return pixels


def palette_bytes(count, seed=3):
    noise = lcg(seed)
    return bytes(next(noise) for _ in range(3 * count))


# ---------------------------------------------------------------------------------------------
# Fixtures
# ---------------------------------------------------------------------------------------------

entries = []


def add(name, data, expect):
    write_bytes(FOLDER, name, data)
    entries.append({"file": name, **expect})


def add_image(name, colour_type, depth, pixels=None, width=W, height=H, interlace=False, plte=None, trns=None,
              extra=None, **build):
    """Writes a decodable crafted fixture and checks the reference decoder reads back its source."""
    pixels = pixels or source(colour_type, depth, width, height)
    data = build_png(width, height, colour_type, depth, pixels, interlace, plte=plte, trns=trns, **build)
    check_reference(name, data, pixels)
    expect = expectation(width, height, colour_type, depth, pixels, plte, trns, interlace)
    expect.update(extra or {})
    add(name, data, expect)
    return data


def check_reference(name, data, pixels):
    decoded = reference_decode(data)[5]
    if [list(row) for row in decoded] != [list(row) for row in pixels]:
        sys.exit(f"{name}: the reference decoder does not read back the source samples")


def add_failure(name, data, outcome, note, **extra):
    add(name, data, {"outcome": outcome, "note": note, **extra})


MATRIX = [(GREY, 1), (GREY, 2), (GREY, 4), (GREY, 8), (GREY, 16), (RGB, 8), (RGB, 16),
          (PALETTE, 1), (PALETTE, 2), (PALETTE, 4), (PALETTE, 8),
          (GREY_ALPHA, 8), (GREY_ALPHA, 16), (RGBA, 8), (RGBA, 16)]
TYPE_NAMES = {GREY: "grey", RGB: "rgb", PALETTE: "pal", GREY_ALPHA: "greya", RGBA: "rgba"}
# Palette sizes: full at 1 and 4 bits, short at 2 and 8 bits so padding to 2^depth is exercised.
PALETTE_SIZES = {1: 2, 2: 3, 4: 16, 8: 200}


def build_matrix():
    """Every colour type at every legal depth, sequential and interlaced, filter types cycling by row."""
    for colour_type, depth in MATRIX:
        for interlace in (False, True):
            name = f"{TYPE_NAMES[colour_type]}{depth}_{'adam7' if interlace else 'seq'}.png"
            if colour_type == PALETTE:
                size = PALETTE_SIZES[depth]
                add_image(name, colour_type, depth, source(colour_type, depth, palette_size=size),
                          interlace=interlace, plte=palette_bytes(size))
            else:
                add_image(name, colour_type, depth, interlace=interlace)


def build_filters():
    """Each filter type alone on every row, at a byte depth (bpp 3 and 8) and a sub-byte depth (bpp 1)."""
    for kind, label in enumerate(["none", "sub", "up", "average", "paeth"]):
        add_image(f"filter_{label}_rgb8.png", RGB, 8, filters=lambda _, k=kind: k)
        add_image(f"filter_{label}_rgba16.png", RGBA, 16, filters=lambda _, k=kind: k)
        add_image(f"filter_{label}_grey2.png", GREY, 2, filters=lambda _, k=kind: k)


def build_pillow():
    """Written by Pillow, whose encoder chooses its own filters and IDAT sizes."""
    width, height = 40, 30
    rgb = photo_rgb(width, height, seed=5)
    alpha = alpha_ramp(width, height)
    for name, mode, colour_type, data in [("pillow_rgb8.png", "RGB", RGB, rgb),
                                          ("pillow_rgba8.png", "RGBA", RGBA, bytes(
                                              b for p in range(width * height) for b in rgb[3 * p:3 * p + 3] + alpha[p:p + 1]))]:
        buf = io.BytesIO()
        Image.frombytes(mode, (width, height), data).save(buf, "PNG")
        channels = CHANNELS[colour_type]
        pixels = [[tuple(data[(y * width + x) * channels:(y * width + x + 1) * channels]) for x in range(width)]
                  for y in range(height)]
        check_reference(name, buf.getvalue(), pixels)
        add(name, buf.getvalue(), expectation(width, height, colour_type, 8, pixels))


def keyed(pixels, key, near):
    """Puts the key colour, and colours sharing only its high bytes, into a diagonal band."""
    out = [list(row) for row in pixels]
    for y, row in enumerate(out):
        for x in range(len(row)):
            if (x + y) % 4 == 0:
                row[x] = key
            elif (x + y) % 4 == 1:
                row[x] = near
    return [tuple(row) for row in out]


def build_transparency():
    grey8 = source(GREY, 8)
    v = grey8[2][5][0]
    add_image("trns_grey8_key.png", GREY, 8, grey8, trns=struct.pack(">H", v))
    add_image("trns_grey8_key_adam7.png", GREY, 8, grey8, interlace=True, trns=struct.pack(">H", v))
    add_image("trns_grey8_value_too_big.png", GREY, 8, grey8, trns=struct.pack(">H", 300))
    add_image("trns_grey8_wrong_length.png", GREY, 8, grey8, trns=b"\x00\x05\x00")
    grey4 = source(GREY, 4)
    add_image("trns_grey4_key.png", GREY, 4, grey4, trns=struct.pack(">H", grey4[0][0][0]))
    grey1 = source(GREY, 1)
    add_image("trns_grey1_key.png", GREY, 1, grey1, trns=struct.pack(">H", 1))

    key16 = (0x1234,)
    grey16 = keyed(source(GREY, 16), key16, (0x12FF,))
    add_image("trns_grey16.png", GREY, 16, grey16, trns=struct.pack(">H", key16[0]))
    add_image("trns_grey16_unused.png", GREY, 16, grey16, trns=struct.pack(">H", 0x0001))

    rgb8 = source(RGB, 8)
    r, g, b = rgb8[4][4]
    add_image("trns_rgb8_key.png", RGB, 8, rgb8, trns=struct.pack(">HHH", r, g, b))
    add_image("trns_rgb8_key_adam7.png", RGB, 8, rgb8, interlace=True, trns=struct.pack(">HHH", r, g, b))
    rgbkey = (0x1111, 0x2222, 0x3333)
    rgb16 = keyed(source(RGB, 16), rgbkey, (0x1199, 0x2222, 0x3333))
    add_image("trns_rgb16.png", RGB, 16, rgb16, trns=struct.pack(">HHH", *rgbkey))
    add_image("trns_rgb16_adam7.png", RGB, 16, rgb16, interlace=True, trns=struct.pack(">HHH", *rgbkey))

    plte = palette_bytes(200)
    pal8 = source(PALETTE, 8, palette_size=200)
    used = sorted({p[0] for row in pal8 for p in row})
    add_image("trns_pal_all_opaque.png", PALETTE, 8, pal8, plte=plte, trns=b"\xff" * 20)
    add_image("trns_pal_one_transparent.png", PALETTE, 8, pal8, plte=plte, trns=b"\xff" * 5 + b"\x00" + b"\xff" * 10)
    add_image("trns_pal_short_one_transparent.png", PALETTE, 8, pal8, plte=plte, trns=b"\xff\xff\x00")
    add_image("trns_pal_partial.png", PALETTE, 8, pal8, plte=plte, trns=bytes(range(0, 250, 10)))
    add_image("trns_pal_two_transparent.png", PALETTE, 8, pal8, plte=plte, trns=b"\x00\xff\x00")
    unused = next(i for i in range(200) if i not in used)
    add_image("trns_pal_partial_unused.png", PALETTE, 8, pal8, plte=plte, trns=b"\xff" * unused + b"\x80")
    add_image("trns_pal_longer_than_palette.png", PALETTE, 2, source(PALETTE, 2, palette_size=3),
              plte=palette_bytes(3), trns=b"\xff\x00\xff\x40\x40")
    pal4 = source(PALETTE, 4)
    add_image("trns_pal4_partial_adam7.png", PALETTE, 4, pal4, interlace=True, plte=palette_bytes(16),
              trns=bytes([0, 64, 128, 255, 200]))
    add_image("trns_pal1_partial.png", PALETTE, 1, source(PALETTE, 1), plte=palette_bytes(2), trns=b"\x80")

    # Indices beyond the PLTE: shown as opaque black, as browsers do.
    beyond = [tuple((p[0] * 7 % 256,) for p in row) for row in pal8]
    add_image("pal_index_beyond_plte.png", PALETTE, 8, beyond, plte=palette_bytes(10))
    add_image("pal_index_beyond_plte_alpha.png", PALETTE, 8, beyond, plte=palette_bytes(10), trns=b"\x00\x80")
    add_image("pal4_index_beyond_plte.png", PALETTE, 4, pal4, plte=palette_bytes(5))
    add_image("plte_longer_than_depth.png", PALETTE, 1, source(PALETTE, 1), plte=palette_bytes(4))

    opaque = [[p[:-1] + (255,) for p in row] for row in source(GREY_ALPHA, 8)]
    add_image("greya8_opaque.png", GREY_ALPHA, 8, opaque)
    opaque = [[p[:-1] + (0xFF00 + (p[0] & 0xFF),) for p in row] for row in source(RGBA, 16)]
    add_image("rgba16_opaque.png", RGBA, 16, opaque)
    opaque = [[p[:-1] + (255,) for p in row] for row in source(RGBA, 8)]
    add_image("rgba8_opaque_adam7.png", RGBA, 8, opaque, interlace=True)
    add_image("trns_on_rgba8_ignored.png", RGBA, 8, trns=b"\x00\x01\x00\x02\x00\x03")


def text_chunk(keyword, text):
    return chunk("tEXt", keyword.encode("latin-1") + b"\0" + text.encode("latin-1"))


def build_structure():
    rgb8 = source(RGB, 8)
    add_image("idat_many_rgb8.png", RGB, 8, rgb8, idat_sizes=[1, 7, 30, 2, 100])
    add_image("idat_one_byte_each_pal4.png", PALETTE, 4, source(PALETTE, 4), plte=palette_bytes(16),
              idat_sizes=[1] * 400)
    add_image("idat_many_rgba16_adam7.png", RGBA, 16, interlace=True, idat_sizes=[5, 5, 300, 1, 1])
    add_image("idat_many_rgba8.png", RGBA, 8, idat_sizes=[1, 1, 64, 64])
    zdata = zlib.compress(raw_image(W, H, RGB, 8, rgb8))
    data = SIGNATURE + chunk("IHDR", ihdr(W, H, 8, RGB)) + chunk("IDAT", b"") + chunk("IDAT", zdata) \
        + chunk("IDAT", b"") + chunk("IEND", b"")
    check_reference("idat_with_empty.png", data, rgb8)
    add("idat_with_empty.png", data, expectation(W, H, RGB, 8, rgb8))

    before = [text_chunk("Title", "Before"), chunk("gAMA", struct.pack(">I", 45455)), chunk("sRGB", b"\0"),
              chunk("prVt", b"private ancillary")]
    add_image("ancillary_around_idat.png", RGB, 8, rgb8, before=before, after=[text_chunk("Comment", "After")])
    add_image("stored_zlib_rgb8.png", RGB, 8, rgb8, level=0)
    add_image("no_iend.png", RGB, 8, rgb8, iend=False)
    add_image("rgb8_1x1.png", RGB, 8, [[(10, 20, 30)]], width=1, height=1)
    add_image("grey1_1x1_adam7.png", GREY, 1, [[(1,)]], width=1, height=1, interlace=True)
    add_image("grey2_3x2_adam7.png", GREY, 2, source(GREY, 2, 3, 2), width=3, height=2, interlace=True)
    add_image("pal1_wide_adam7.png", PALETTE, 1, source(PALETTE, 1, 70, 3), width=70, height=3, interlace=True,
              plte=palette_bytes(2))

    # Image data longer than the image needs: decoding stops once every row is read, so a stream
    # that would inflate to far more (10 MB of zeros here) costs no more than the image.
    zeros = zlib.compress(b"\0" * (10 << 20), 9)
    pixels = [[(0, 0, 0, 0)] * 16 for _ in range(16)]
    data = SIGNATURE + chunk("IHDR", ihdr(16, 16, 8, RGBA)) + chunk("IDAT", zeros) + chunk("IEND", b"")
    add("excess_image_data_rgba8.png", data, expectation(16, 16, RGBA, 8, pixels))


def build_metadata():
    rgb8 = source(RGB, 8)
    add_image("phys_metre.png", RGB, 8, rgb8, before=[chunk("pHYs", struct.pack(">IIB", 2835, 3780, 1))],
              extra={"resolution": [28.35, 37.8, "PixelsPerCentimetre"]})
    add_image("phys_aspect.png", RGB, 8, rgb8, before=[chunk("pHYs", struct.pack(">IIB", 2, 1, 0))],
              extra={"resolution": [2, 1, "AspectRatio"]})
    add_image("phys_unknown_unit.png", RGB, 8, rgb8, before=[chunk("pHYs", struct.pack(">IIB", 300, 300, 7))],
              extra={"resolution": [0, 0, "AspectRatio"]})

    exif = Image.Exif()
    exif[0x010F] = "Acme"
    exif[0x0110] = "TestCam 1000"
    exif[0x0112] = 6
    block = exif.tobytes()
    if block.startswith(b"Exif\0\0"):
        block = block[6:]
    add_image("exif.png", RGBA, 8, before=[chunk("eXIf", block)],
              extra={"exif": {"Make": "Acme", "Model": "TestCam 1000", "Orientation": 6}})
    add_image("exif_after_idat.png", RGB, 8, rgb8, after=[chunk("eXIf", block)], extra={"exif": {"Make": "Acme"}})


def build_failures():
    rgb8 = source(RGB, 8)
    rgba8 = source(RGBA, 8)
    good_rgb = build_png(W, H, RGB, 8, rgb8)
    good_rgba = build_png(W, H, RGBA, 8, rgba8)
    head = SIGNATURE + chunk("IHDR", ihdr(W, H, 8, RGB))
    head_rgba = SIGNATURE + chunk("IHDR", ihdr(W, H, 8, RGBA))
    z_rgb = zlib.compress(raw_image(W, H, RGB, 8, rgb8))
    z_rgba = zlib.compress(raw_image(W, H, RGBA, 8, rgba8))
    iend = chunk("IEND", b"")

    add_failure("signature_only.png", SIGNATURE, "corrupt", "No IHDR.")
    add_failure("truncated_ihdr.png", good_rgb[:20], "corrupt", "Ends inside the IHDR chunk.")
    idat_at = good_rgba.index(b"IDAT")
    add_failure("truncated_idat_rgba8.png", good_rgba[:idat_at + 60], "corrupt", "Ends inside the IDAT chunk.")
    idat_at = good_rgb.index(b"IDAT")
    add_failure("truncated_idat_rgb8.png", good_rgb[:idat_at + 60], "corrupt",
                "Ends inside the IDAT chunk; caught by chunk bounds even on the encoded path.")

    short_rgba = zlib.compress(raw_image(W, H - 3, RGBA, 8, rgba8[:H - 3]))
    add_failure("short_image_data_rgba8.png", head_rgba + chunk("IDAT", short_rgba) + iend, "corrupt",
                "A complete zlib stream holding three rows too few.")
    short_rgb = zlib.compress(raw_image(W, H - 3, RGB, 8, rgb8[:H - 3]))
    add_failure("short_image_data_rgb8.png", head + chunk("IDAT", short_rgb) + iend, "corrupt",
                "Three rows too few. Only seen when decoding: the encoded path does not inflate.",
                options={"allowEncoded": False})

    bad_header = bytes([0x77]) + z_rgb[1:]
    add_failure("bad_zlib_header_rgb8.png", head + chunk("IDAT", bad_header) + iend, "corrupt",
                "Compression method 7 in the zlib header, on the encoded path.")
    add_failure("bad_zlib_header_rgba8.png", head_rgba + chunk("IDAT", bytes([0x77]) + z_rgba[1:]) + iend, "corrupt",
                "Compression method 7 in the zlib header, on the decoding path.")
    fdict = bytes([0x78, 0x20 + (31 - (0x7820 % 31)) % 31])
    add_failure("zlib_preset_dictionary.png", head + chunk("IDAT", fdict + z_rgb[2:]) + iend, "corrupt",
                "FDICT set: PNG forbids a preset dictionary.")
    add_failure("zlib_one_byte.png", head + chunk("IDAT", b"\x78") + iend, "corrupt", "One byte of image data.")
    garbage = z_rgba[:2] + b"\xff" * 40
    add_failure("bad_deflate_rgba8.png", head_rgba + chunk("IDAT", garbage) + iend, "corrupt",
                "A valid zlib header followed by an invalid deflate block type.")
    bad_filter = bytearray(raw_image(W, H, RGBA, 8, rgba8))
    bad_filter[(1 + 4 * W) * 2] = 5
    add_failure("bad_filter_type.png", head_rgba + chunk("IDAT", zlib.compress(bytes(bad_filter))) + iend, "corrupt",
                "Row 2 has filter type 5.")

    def with_ihdr(payload, idat=z_rgb):
        return SIGNATURE + chunk("IHDR", payload) + chunk("IDAT", idat) + iend

    add_failure("ihdr_colour_type_5.png", with_ihdr(ihdr(W, H, 8, 5)), "corrupt", "Colour type 5 does not exist.")
    add_failure("ihdr_rgb_depth_4.png", with_ihdr(ihdr(W, H, 4, RGB)), "corrupt", "RGB at 4 bits is not allowed.")
    add_failure("ihdr_palette_depth_16.png", with_ihdr(ihdr(W, H, 16, PALETTE)), "corrupt", "Palette at 16 bits is not allowed.")
    add_failure("ihdr_zero_width.png", with_ihdr(ihdr(0, H, 8, RGB)), "corrupt", "Width 0.")
    add_failure("ihdr_width_over_2_31.png", with_ihdr(ihdr(0x80000000, 1, 8, RGB)), "corrupt", "Width beyond 2^31 - 1.")
    add_failure("ihdr_interlace_2.png", with_ihdr(ihdr(W, H, 8, RGB, interlace=2)), "corrupt", "Interlace method 2.")
    add_failure("ihdr_compression_1.png", with_ihdr(ihdr(W, H, 8, RGB, compression=1)), "corrupt", "Compression method 1.")
    add_failure("ihdr_filter_method_1.png", with_ihdr(ihdr(W, H, 8, RGB, filter_method=1)), "corrupt", "Filter method 1.")
    add_failure("ihdr_length_14.png", with_ihdr(ihdr(W, H, 8, RGB) + b"\0"), "corrupt", "IHDR of 14 bytes.")
    add_failure("ihdr_not_first.png", SIGNATURE + text_chunk("Title", "x") + chunk("IHDR", ihdr(W, H, 8, RGB))
                + chunk("IDAT", z_rgb) + iend, "corrupt", "A tEXt chunk before IHDR.")
    add_failure("two_ihdr.png", head + chunk("IHDR", ihdr(W, H, 8, RGB)) + chunk("IDAT", z_rgb) + iend, "corrupt",
                "Two IHDR chunks.")
    add_failure("no_idat.png", head + iend, "corrupt", "No IDAT chunk.")

    pal = source(PALETTE, 4)
    z_pal = zlib.compress(raw_image(W, H, PALETTE, 4, pal))
    head_pal = SIGNATURE + chunk("IHDR", ihdr(W, H, 4, PALETTE))
    add_failure("no_plte.png", head_pal + chunk("IDAT", z_pal) + iend, "corrupt", "Palette image without PLTE.")
    add_failure("plte_length_10.png", head_pal + chunk("PLTE", b"\0" * 10) + chunk("IDAT", z_pal) + iend, "corrupt",
                "PLTE not a multiple of 3.")
    add_failure("plte_empty.png", head_pal + chunk("PLTE", b"") + chunk("IDAT", z_pal) + iend, "corrupt", "Empty PLTE.")
    add_failure("plte_257_entries.png", SIGNATURE + chunk("IHDR", ihdr(W, H, 8, PALETTE)) + chunk("PLTE", b"\0" * 771)
                + chunk("IDAT", z_pal) + iend, "corrupt", "PLTE with 257 entries.")
    add_failure("two_plte.png", head_pal + chunk("PLTE", palette_bytes(16)) + chunk("PLTE", palette_bytes(16))
                + chunk("IDAT", z_pal) + iend, "corrupt", "Two PLTE chunks.")
    add_failure("idat_not_consecutive.png", head + chunk("IDAT", z_rgb[:50]) + text_chunk("Title", "x")
                + chunk("IDAT", z_rgb[50:]) + iend, "corrupt", "A tEXt chunk between IDAT chunks.")
    add_failure("unknown_critical_chunk.png", head + chunk("ABCD", b"1234") + chunk("IDAT", z_rgb) + iend,
                "unsupported", "An unknown critical chunk must not be ignored.")
    add_failure("bad_chunk_type.png", head + chunk(b"AB1D", b"") + chunk("IDAT", z_rgb) + iend, "corrupt",
                "A chunk type with a digit.")
    add_failure("chunk_length_overflow.png", head + struct.pack(">I", 0xFFFFFFF0) + b"IDAT" + z_rgb, "corrupt",
                "An IDAT length far beyond the file.")
    add_failure("huge_dimensions.png", SIGNATURE + chunk("IHDR", ihdr(100000, 100000, 8, RGB)) + chunk("IDAT", z_rgb)
                + iend, "limit", "10^10 pixels, beyond the default MaxPixels.")


# ---------------------------------------------------------------------------------------------
# PngSuite
# ---------------------------------------------------------------------------------------------

# What the PNG specification makes of each x*.png file, and so what TFM.Imaging reports.
SUITE_FAILURES = {
    "xs1n0g01.png": ("unsupported", "Unknown", "Signature byte 1 has its top bit cleared: not recognised as PNG."),
    "xs2n0g01.png": ("unsupported", "Unknown", "Signature byte 2 is 'Q': not recognised as PNG."),
    "xs4n0g01.png": ("unsupported", "Unknown", "Signature byte 4 is lower case: not recognised as PNG."),
    "xs7n0g01.png": ("unsupported", "Unknown", "Signature byte 7 is a space: not recognised as PNG."),
    "xcrn0g04.png": ("unsupported", "Unknown", "Line ends converted to CR LF damage the signature: not recognised as PNG."),
    "xlfn0g04.png": ("unsupported", "Unknown", "Line ends converted to LF damage the signature: not recognised as PNG."),
    "xc1n0g08.png": ("corrupt", "Png", "Colour type 1 does not exist."),
    "xc9n2c08.png": ("corrupt", "Png", "Colour type 9 does not exist."),
    "xd0n2c08.png": ("corrupt", "Png", "Bit depth 0."),
    "xd3n2c08.png": ("corrupt", "Png", "Bit depth 3."),
    "xd9n2c08.png": ("corrupt", "Png", "Bit depth 99."),
    "xdtn0g01.png": ("corrupt", "Png", "No IDAT chunk."),
}

# The spec calls these corrupt (bad CRC), but TFM.Imaging does not verify CRCs, so they decode.
SUITE_CRC_ONLY = {
    "xhdn0g08.png": "IHDR CRC is wrong. The spec makes this an error; CRCs are not verified, so it decodes.",
    "xcsn0g01.png": "IDAT CRC is wrong. The spec makes this an error; CRCs are not verified, so it decodes.",
}


def build_pngsuite():
    folder = os.path.join(HERE, FOLDER, "pngsuite")
    os.makedirs(folder, exist_ok=True)
    with urllib.request.urlopen(SUITE_URL, timeout=60) as response:
        archive = zipfile.ZipFile(io.BytesIO(response.read()))

    licence = archive.read("PngSuite.LICENSE").decode("latin-1").replace("\r\n", "\n").strip()
    readme = archive.read("PngSuite.README").decode("latin-1").replace("\r\n", "\n").strip()
    with open(os.path.join(folder, "LICENCE.txt"), "w", encoding="utf-8", newline="\n") as f:
        f.write(f"PngSuite, from {SUITE_URL}\nby Willem van Schaik.\n\n{licence}\n\n{readme}\n")

    for name in sorted(n for n in archive.namelist() if n.endswith(".png")):
        data = archive.read(name)
        file = f"pngsuite/{name}"
        if name in SUITE_FAILURES:
            outcome, error_format, note = SUITE_FAILURES[name]
            add(file, data, {"outcome": outcome, "errorFormat": error_format, "note": note})
            continue

        width, height, colour_type, depth, interlace, pixels, plte, trns, phys, exif = reference_decode(data)
        expect = expectation(width, height, colour_type, depth, pixels, plte, trns, interlace)
        if name in SUITE_CRC_ONLY:
            expect["note"] = SUITE_CRC_ONLY[name]
        if phys is not None:
            expect["resolution"] = phys_expectation(phys) or [0, 0, "AspectRatio"]
        if exif is not None:
            tags = Image.Exif()
            tags.load(exif)
            names = {0x010F: "Make", 0x0110: "Model", 0x0112: "Orientation", 0x0131: "Software"}
            found = {names[t]: tags[t] for t in names if t in tags}
            if found:
                expect["exif"] = {k: (v.strip("\0") if isinstance(v, str) else v) for k, v in found.items()}
        add(file, data, expect)


build_matrix()
build_filters()
build_pillow()
build_transparency()
build_structure()
build_metadata()
build_failures()
build_pngsuite()

write_manifest(FOLDER, entries)
total = sum(os.path.getsize(os.path.join(HERE, FOLDER, e["file"])) for e in entries)
print(len(entries), "PNG fixtures,", total, "bytes")
