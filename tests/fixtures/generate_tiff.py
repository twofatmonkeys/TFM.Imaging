"""TIFF fixtures.

Pillow (with libtiff) writes the common cases, so those fixtures come from an encoder that is not
ours. A small TIFF writer below crafts what Pillow cannot: big-endian and BigTIFF files, tiles with
edge padding, planar data, the horizontal predictor at 16 bits, premultiplied alpha, WhiteIsZero,
palettes below 8 bits, FillOrder 2, YCbCr, and the unsupported and corrupt cases.

Every expected result is computed from the source samples (canonical RGBA8 as Canonical.ToRgba
produces, or the raw CMYK bytes), never from a decoder. Pillow's decoder is used only as a cross
check on the files this script writes, and pypdf's CCITTFaxDecode (which hands the data to libtiff
with PDF's BlackIs1 mapped to a photometric interpretation) as a cross check on the CCITT
parameters a PDF consumer is given.
"""
import io
import struct
import zlib

from PIL import Image
from pypdf.filters import CCITTFaxDecode
from pypdf.generic import BooleanObject, DictionaryObject, NameObject, NumberObject

from common import alpha_ramp, lcg, photo_rgb, sha256, write_bytes, write_manifest

FOLDER = "tiff"
W, H = 37, 23
entries = []


def add(name, data, **expect):
    write_bytes(FOLDER, name, data)
    entries.append({"file": name, **expect})


# ---------------------------------------------------------------------------------------------
# Source samples
# ---------------------------------------------------------------------------------------------

RGB = photo_rgb(W, H)
GREY = bytes(RGB[3 * p] for p in range(W * H))
ALPHA = alpha_ramp(W, H)


def noise(count, seed):
    stream = lcg(seed)
    return [next(stream) for _ in range(count)]


def sixteen(values8, seed):
    """16-bit samples whose high byte is the given 8-bit value and whose low byte is noise, so a
    decoder that keeps the wrong byte fails."""
    low = noise(len(values8), seed)
    return [(v << 8) | n for v, n in zip(values8, low)]


def low_bits(values8, bits):
    return [v >> (8 - bits) for v in values8]


# ---------------------------------------------------------------------------------------------
# Expected results
# ---------------------------------------------------------------------------------------------

def rgba(colour, alpha=None):
    """colour: a flat list of 8-bit RGB samples."""
    out = bytearray(len(colour) // 3 * 4)
    for p in range(len(colour) // 3):
        out[4 * p:4 * p + 3] = bytes(colour[3 * p:3 * p + 3])
        out[4 * p + 3] = 255 if alpha is None else alpha[p]
    return bytes(out)


def grey_rgba(values, bits, alpha=None):
    top = (1 << bits) - 1
    return rgba([v * 255 // top for v in values for _ in range(3)], alpha)


def palette_rgba(indexes, palette):
    return rgba([palette[3 * i + c] for i in indexes for c in range(3)])


def unpremultiply(colour, alpha, channels):
    out = list(colour)
    for p, a in enumerate(alpha):
        if a in (0, 255):
            continue
        for c in range(channels):
            i = p * channels + c
            out[i] = min(255, (out[i] * 255 + a // 2) // a)
    return out


def ycbcr_to_rgb(samples):
    out = []
    for i in range(0, len(samples), 3):
        y, cb, cr = samples[i], samples[i + 1] - 128, samples[i + 2] - 128
        for value in (y + ((91881 * cr + 32768) >> 16),
                      y + ((-22554 * cb - 46802 * cr + 32768) >> 16),
                      y + ((116130 * cb + 32768) >> 16)):
            out.append(max(0, min(255, value)))
    return out


def decoded(colour, bits, rgba_bytes=None, cmyk=None, alpha=False, **more):
    expect = {"outcome": "decoded", "width": more.pop("width", W), "height": more.pop("height", H),
              "colour": colour, "bitsPerComponent": bits, "hasAlpha": alpha}
    if cmyk is not None:
        expect["cmykSha256"] = sha256(bytes(cmyk))
    else:
        expect["rgbaSha256"] = sha256(rgba_bytes)
    expect.update(more)
    return expect


# ---------------------------------------------------------------------------------------------
# A small TIFF writer
# ---------------------------------------------------------------------------------------------

BYTE, ASCII, SHORT, LONG, RATIONAL, UNDEFINED, FLOAT, LONG8 = 1, 2, 3, 4, 5, 7, 11, 16
FORMATS = {BYTE: "B", SHORT: "H", LONG: "I", UNDEFINED: "B", FLOAT: "f", LONG8: "Q"}
SIZES = {BYTE: 1, ASCII: 1, SHORT: 2, LONG: 4, RATIONAL: 8, UNDEFINED: 1, FLOAT: 4, LONG8: 8}


def encode_values(e, kind, values):
    if kind == ASCII:
        return values.encode("latin-1") + b"\0"
    if kind == RATIONAL:
        return b"".join(struct.pack(e + "II", n, d) for n, d in values)
    return b"".join(struct.pack(e + FORMATS[kind], v) for v in values)


def write_ifd(out, e, bigtiff, tags):
    inline = 8 if bigtiff else 4
    word = "Q" if bigtiff else "I"
    placed = {}
    for tag in sorted(tags):
        kind, values = tags[tag]
        raw = encode_values(e, kind, values)
        count = len(raw) // SIZES[kind]
        if len(raw) > inline:
            if len(out) % 2:
                out += b"\0"
            placed[tag] = (kind, count, struct.pack(e + word, len(out)))
            out += raw
        else:
            placed[tag] = (kind, count, raw.ljust(inline, b"\0"))
    if len(out) % 2:
        out += b"\0"
    offset = len(out)
    out += struct.pack(e + ("Q" if bigtiff else "H"), len(tags))
    for tag in sorted(tags):
        kind, count, value = placed[tag]
        out += struct.pack(e + "HH", tag, kind) + struct.pack(e + word, count) + value
    out += struct.pack(e + word, 0)
    return offset


def build(tags, chunks, *, big_endian=False, bigtiff=False, tiled=False, offsets=None, counts=True, exif=None):
    """Writes a TIFF: header, the strip or tile data, then the directory. offsets overrides the
    real chunk offsets; counts may be False (leave the byte counts out) or a list to write."""
    e = ">" if big_endian else "<"
    out = bytearray(b"MM" if big_endian else b"II")
    out += struct.pack(e + "HHHQ", 43, 8, 0, 0) if bigtiff else struct.pack(e + "HI", 42, 0)

    real = []
    for chunk in chunks:
        if len(out) % 2:
            out += b"\0"
        real.append(len(out))
        out += chunk

    tags = dict(tags)
    pointer = LONG8 if bigtiff else LONG
    tags[324 if tiled else 273] = (pointer, offsets if offsets is not None else real)
    if counts is True:
        tags[325 if tiled else 279] = (pointer, [len(c) for c in chunks])
    elif counts is not False:
        tags[325 if tiled else 279] = (pointer, counts)
    if exif is not None:
        tags[34665] = (pointer, [write_ifd(out, e, bigtiff, exif)])

    first = write_ifd(out, e, bigtiff, tags)
    if bigtiff:
        struct.pack_into(e + "Q", out, 8, first)
    else:
        struct.pack_into(e + "I", out, 4, first)
    return bytes(out)


def base_tags(width, height, bits, spp, photometric, compression, rps=None, extra=None):
    tags = {256: (LONG, [width]), 257: (LONG, [height]), 258: (SHORT, [bits] * spp),
            259: (SHORT, [compression]), 262: (SHORT, [photometric]), 277: (SHORT, [spp])}
    if rps is not None:
        tags[278] = (LONG, [rps])
    if extra:
        tags.update(extra)
    return tags


def pack_row(samples, bits, e):
    if bits == 16:
        return struct.pack(e + "%dH" % len(samples), *samples)
    if bits == 8:
        return bytes(samples)
    out = bytearray((len(samples) * bits + 7) // 8)
    for i, v in enumerate(samples):
        bit = i * bits
        out[bit >> 3] |= v << (8 - bits - (bit & 7))
    return bytes(out)


def difference(samples, step, bits):
    mask = (1 << bits) - 1
    return samples[:step] + [(samples[i] - samples[i - step]) & mask for i in range(step, len(samples))]


def reverse_bits(data):
    return bytes(int("{:08b}".format(b)[::-1], 2) for b in data)


def chunks_of(samples, width, height, spp, bits, compress, *, rps=None, tile=None, planar=False,
              predictor=False, big_endian=False, fill_order2=False, pad=0x5A):
    """Splits chunky samples (width x height x spp) into strips or tiles, one plane per sample
    when planar, with optional predictor, compression and bit reversal. Tile padding uses a
    recognisable value so a decoder that shows it fails."""
    e = ">" if big_endian else "<"
    pad &= (1 << bits) - 1
    planes = range(spp) if planar else [None]
    per_pixel = 1 if planar else spp
    cw, ch = tile if tile else (width, rps or height)
    out = []
    for plane in planes:
        for ty in range(0, height, ch):
            for tx in range(0, width, cw):
                rows = []
                last = ch if tile else min(ch, height - ty)
                for y in range(ty, ty + last):
                    row = []
                    for x in range(tx, tx + cw):
                        if x < width and y < height:
                            base = (y * width + x) * spp
                            row += [samples[base + plane]] if planar else samples[base:base + spp]
                        else:
                            row += [pad] * per_pixel
                    if predictor:
                        row = difference(row, per_pixel, bits)
                    rows.append(pack_row(row, bits, e))
                data = compress(b"".join(rows))
                out.append(reverse_bits(data) if fill_order2 else data)
    return out


def none(data):
    return data


def deflate(data):
    return zlib.compress(data, 9)


def packbits(data):
    out = bytearray()
    i = 0
    while i < len(data):
        run = 1
        while i + run < len(data) and run < 128 and data[i + run] == data[i]:
            run += 1
        if run >= 3:
            out += bytes([(257 - run) & 0xFF, data[i]])
            i += run
            continue
        start = i
        while i < len(data) and i - start < 128:
            if i + 2 < len(data) and data[i] == data[i + 1] == data[i + 2]:
                break
            i += 1
        out += bytes([i - start - 1]) + data[start:i]
    return bytes(out)


def lzw(data):
    """TIFF 6.0 LZW, as libtiff writes it: MSB first, the code width growing when the next free
    code passes the current maximum (the decoder, one entry behind, sees this one code early),
    and a clear code when the table fills."""
    out = bytearray()
    acc = 0
    nbits = 0

    def put(code, width):
        nonlocal acc, nbits
        acc = (acc << width) | code
        nbits += width
        while nbits >= 8:
            nbits -= 8
            out.append((acc >> nbits) & 0xFF)

    width = 9
    table = {bytes([i]): i for i in range(256)}
    free = 258
    put(256, width)
    w = b""
    for b in data:
        wc = w + bytes([b])
        if wc in table:
            w = wc
            continue
        put(table[w], width)
        table[wc] = free
        free += 1
        if free == 4094:
            put(256, width)
            table = {bytes([i]): i for i in range(256)}
            free = 258
            width = 9
        elif free > (1 << width) - 1:
            width += 1
        w = bytes([b])
    if w:
        put(table[w], width)
        free += 1
        if free > (1 << width) - 1 and width < 12:
            width += 1
    put(257, width)
    if nbits:
        out.append((acc << (8 - nbits)) & 0xFF)
    return bytes(out)


def pillow_rgba(data):
    """Pillow's reading of a file, for the cross check only."""
    return Image.open(io.BytesIO(data)).convert("RGBA").tobytes()


def check(data, expected_rgba):
    got = pillow_rgba(data)
    assert got == expected_rgba, "Pillow disagrees with the expected pixels"


# ---------------------------------------------------------------------------------------------
# Pillow (libtiff) encoded
# ---------------------------------------------------------------------------------------------

def pillow(img, **kw):
    buf = io.BytesIO()
    img.save(buf, "TIFF", **kw)
    return buf.getvalue()


rgb_image = Image.frombytes("RGB", (W, H), RGB)
grey_image = Image.frombytes("L", (W, H), GREY)
RGB_RGBA = rgba(list(RGB))
GREY_RGBA = grey_rgba(list(GREY), 8)

add("pil_rgb_none_300dpi.tif", pillow(rgb_image, compression="raw", dpi=(300, 300)),
    **decoded("Rgb", 8, RGB_RGBA, resolution=[300, 300, "PixelsPerInch"]))
add("pil_rgb_lzw.tif", pillow(rgb_image, compression="tiff_lzw"), **decoded("Rgb", 8, RGB_RGBA))
add("pil_rgb_lzw_predictor_strips.tif", pillow(rgb_image, compression="tiff_lzw", tiffinfo={317: 2, 278: 4}),
    **decoded("Rgb", 8, RGB_RGBA))
add("pil_rgb_deflate.tif", pillow(rgb_image, compression="tiff_adobe_deflate"), **decoded("Rgb", 8, RGB_RGBA))
add("pil_rgb_packbits.tif", pillow(rgb_image, compression="packbits"), **decoded("Rgb", 8, RGB_RGBA))
add("pil_grey_lzw.tif", pillow(grey_image, compression="tiff_lzw"), **decoded("Grey", 8, GREY_RGBA))

GREY16 = sixteen(list(GREY), 7)
grey16_image = Image.frombytes("I;16", (W, H), struct.pack("<%dH" % len(GREY16), *GREY16))
add("pil_grey16_deflate.tif", pillow(grey16_image, compression="tiff_adobe_deflate"), **decoded("Grey", 8, GREY_RGBA))

PALETTE = [(i * 37) & 0xFF for i in range(256)] + [(i * 91 + 13) & 0xFF for i in range(256)] + [255 - i for i in range(256)]
PALETTE_RGB = [PALETTE[c * 256 + i] for i in range(256) for c in range(3)]
palette_image = Image.frombytes("P", (W, H), GREY)
palette_image.putpalette(PALETTE_RGB)
data = pillow(palette_image, compression="tiff_lzw")
assert [v >> 8 for v in Image.open(io.BytesIO(data)).tag_v2[320]] == PALETTE
add("pil_palette8_lzw.tif", data, **decoded("Indexed", 8, palette_rgba(list(GREY), PALETTE_RGB)))

rgba_image = Image.frombytes("RGBA", (W, H), rgba(list(RGB), ALPHA))
add("pil_rgba_deflate.tif", pillow(rgba_image, compression="tiff_adobe_deflate"),
    **decoded("Rgb", 8, rgba(list(RGB), ALPHA), alpha=True))
add("pil_rgba_opaque_lzw.tif", pillow(Image.frombytes("RGBA", (W, H), rgba(list(RGB))), compression="tiff_lzw"),
    **decoded("Rgb", 8, RGB_RGBA, alpha=False))

la_bytes = bytes(v for p in range(W * H) for v in (GREY[p], ALPHA[p]))
add("pil_grey_alpha_packbits.tif", pillow(Image.frombytes("LA", (W, H), la_bytes), compression="packbits"),
    **decoded("Grey", 8, grey_rgba(list(GREY), 8, ALPHA), alpha=True))

CMYK = bytes((RGB[3 * p + c] if c < 3 else GREY[p] // 2) for p in range(W * H) for c in range(4))
add("pil_cmyk_lzw.tif", pillow(Image.frombytes("CMYK", (W, H), CMYK), compression="tiff_lzw"),
    **decoded("Cmyk", 8, cmyk=CMYK))

BILEVEL = [1 if (GREY[p] > 128) != ((p // W + p % W) % 7 == 0) else 0 for p in range(W * H)]
bilevel_image = Image.frombytes("1", (W, H), b"".join(pack_row(BILEVEL[y * W:(y + 1) * W], 1, "<") for y in range(H)))
BILEVEL_RGBA = grey_rgba(BILEVEL, 1)
for compression, name in (("raw", "none"), ("packbits", "packbits"), ("tiff_lzw", "lzw")):
    add(f"pil_bilevel_{name}.tif", pillow(bilevel_image, compression=compression), **decoded("Grey", 1, BILEVEL_RGBA))

# ---------------------------------------------------------------------------------------------
# CCITT
# ---------------------------------------------------------------------------------------------

def runs_bitmap():
    """Rows built to use every T.4 code: all terminating run lengths of both colours, every
    make-up code including the extended ones and runs past 2560, and rows whose edges drift by
    up to three pixels, appear and vanish, so two-dimensional coding uses every mode."""
    width = 2800
    rows = []

    def row_from_runs(runs):
        bits = []
        white = True
        for run in runs:
            bits += [1 if white else 0] * run
            white = not white
        bits += [1 if white else 0] * (width - len(bits))
        return bits[:width]

    rows.append(row_from_runs([r for i in range(1, 41) for r in (i, i)]))
    rows.append(row_from_runs([r for i in range(41, 64) for r in (i, i)]))
    rows.append(row_from_runs([0, 1, 2, 3, 63, 64, 65]))
    rows.append([1] * width)
    rows.append([0] * width)
    for m in range(1, 44):
        white = 64 * m + (m * 7) % 64
        rows.append(row_from_runs([min(white, width), width - min(white, width)]))
    rows.append(row_from_runs([0, 2700]))
    rows.append(row_from_runs([2600]))

    stream = lcg(99)
    edges = sorted({next(stream) * 11 for _ in range(60)})
    for _ in range(40):
        moved = []
        for edge in edges:
            r = next(stream)
            if r < 12:
                continue
            moved.append(max(0, min(width - 1, edge + (r % 7) - 3)))
            if r > 245:
                moved.append(max(0, min(width - 1, edge + 40 + r % 30)))
        edges = sorted(set(moved))
        rows.append(row_from_runs([b - a for a, b in zip([0] + edges, edges)]))
    return width, rows


def bitmap_image(width, rows):
    packed = b"".join(pack_row(r, 1, "<") for r in rows)
    return Image.frombytes("1", (width, len(rows)), packed)


def strip_of(data, index=0):
    tiff = Image.open(io.BytesIO(data))
    offset, count = tiff.tag_v2[273][index], tiff.tag_v2[279][index]
    return data[offset:offset + count]


def ccitt_params(k, black_is_1, align, eol):
    return {"k": k, "blackIs1": black_is_1, "encodedByteAlign": align, "endOfLine": eol}


def pdf_consumer_bits(encoded, width, height, k, black_is_1):
    """What a PDF consumer draws from the data and parameters, via pypdf's CCITTFaxDecode (which
    wraps the data as a TIFF for libtiff, mapping BlackIs1 to the photometric interpretation),
    as packed rows where 1 is white."""
    parms = DictionaryObject({NameObject("/K"): NumberObject(k), NameObject("/Columns"): NumberObject(width),
                              NameObject("/BlackIs1"): BooleanObject(black_is_1)})
    tiff = CCITTFaxDecode.decode(encoded, parms, height=height)
    return Image.open(io.BytesIO(tiff)).convert("1").tobytes()


CW, CROWS = runs_bitmap()
CH = len(CROWS)
CFLAT = [b for row in CROWS for b in row]
C_RGBA = grey_rgba(CFLAT, 1)
C_INVERTED_RGBA = grey_rgba([1 - b for b in CFLAT], 1)
C_PACKED = b"".join(pack_row(r, 1, "<") for r in CROWS)
c_image = bitmap_image(CW, CROWS)


def ccitt_file(strip, photometric, compression, extra=None, fill_order2=False):
    tags = base_tags(CW, CH, 1, 1, photometric, compression, rps=CH, extra=extra)
    if fill_order2:
        tags[266] = (SHORT, [2])
        strip = reverse_bits(strip)
    return build(tags, [strip])


g4 = strip_of(pillow(c_image, compression="group4"))
g3 = strip_of(pillow(c_image, compression="group3"))
g3_2d = strip_of(pillow(c_image, compression="group3", tiffinfo={292: 1}))
g3_fill = strip_of(pillow(c_image, compression="group3", tiffinfo={292: 4}))
g3_2d_fill = strip_of(pillow(c_image, compression="group3", tiffinfo={292: 5}))
mh = strip_of(pillow(c_image, compression="tiff_ccitt"))

# Pillow writes CCITT as BlackIsZero, and libtiff codes a 1 bit as a black run whatever the
# photometric interpretation, so the same strip relabelled WhiteIsZero shows inverted.
assert Image.open(io.BytesIO(ccitt_file(g4, 1, 4))).tobytes() == C_PACKED
assert Image.open(io.BytesIO(ccitt_file(g4, 0, 4))).convert("L").tobytes() == bytes(0 if b else 255 for b in CFLAT)

# The parameters this library returns, given to a PDF consumer, must reproduce the source.
assert pdf_consumer_bits(g4, CW, CH, -1, True) == C_PACKED
assert pdf_consumer_bits(g3, CW, CH, 0, True) == C_PACKED
assert pdf_consumer_bits(g4, CW, CH, -1, False) == bytes(~b & 0xFF for b in C_PACKED)

ccitt_size = {"width": CW, "height": CH}
add("ccitt_g4.tif", ccitt_file(g4, 1, 4), outcome="encoded", colour="Grey", bitsPerComponent=1, hasAlpha=False,
    ccitt=ccitt_params(-1, True, False, False), rgbaSha256=sha256(C_RGBA), **ccitt_size)
add("ccitt_g4_whiteiszero.tif", ccitt_file(g4, 0, 4), outcome="encoded", colour="Grey", bitsPerComponent=1,
    hasAlpha=False, ccitt=ccitt_params(-1, False, False, False), rgbaSha256=sha256(C_INVERTED_RGBA), **ccitt_size)
add("ccitt_g4_fillorder2.tif", ccitt_file(g4, 1, 4, fill_order2=True), outcome="encoded", colour="Grey",
    bitsPerComponent=1, hasAlpha=False, ccitt=ccitt_params(-1, True, False, False), rgbaSha256=sha256(C_RGBA), **ccitt_size)
add("ccitt_g3_1d.tif", ccitt_file(g3, 1, 3), outcome="encoded", colour="Grey", bitsPerComponent=1, hasAlpha=False,
    ccitt=ccitt_params(0, True, False, True), rgbaSha256=sha256(C_RGBA), **ccitt_size)
add("ccitt_g3_2d.tif", ccitt_file(g3_2d, 1, 3, {292: (LONG, [1])}), outcome="encoded", colour="Grey",
    bitsPerComponent=1, hasAlpha=False, ccitt=ccitt_params(4, True, False, True), rgbaSha256=sha256(C_RGBA), **ccitt_size)
add("ccitt_g3_1d_fill_whiteiszero.tif", ccitt_file(g3_fill, 0, 3, {292: (LONG, [4])}), outcome="encoded", colour="Grey",
    bitsPerComponent=1, hasAlpha=False, ccitt=ccitt_params(0, False, True, True), rgbaSha256=sha256(C_INVERTED_RGBA), **ccitt_size)
add("ccitt_g3_2d_fill.tif", ccitt_file(g3_2d_fill, 1, 3, {292: (LONG, [5])}), outcome="encoded", colour="Grey",
    bitsPerComponent=1, hasAlpha=False, ccitt=ccitt_params(4, True, True, True), rgbaSha256=sha256(C_RGBA), **ccitt_size)
add("ccitt_mh.tif", ccitt_file(mh, 1, 2), outcome="encoded", colour="Grey", bitsPerComponent=1, hasAlpha=False,
    ccitt=ccitt_params(0, True, True, False), rgbaSha256=sha256(C_RGBA), **ccitt_size)

# Several strips are decoded rather than handed back.
add("ccitt_g4_strips.tif", pillow(c_image, compression="group4", tiffinfo={278: 17}),
    **decoded("Grey", 1, C_RGBA, **ccitt_size))
add("ccitt_g3_2d_fill_strips.tif", pillow(c_image, compression="group3", tiffinfo={292: 5, 278: 10}),
    **decoded("Grey", 1, C_RGBA, **ccitt_size))
mh_strips = pillow(c_image, compression="tiff_ccitt", tiffinfo={278: 30})
add("ccitt_mh_strips.tif", mh_strips, **decoded("Grey", 1, C_RGBA, **ccitt_size))
wiz_strips = [strip_of(pillow(bitmap_image(CW, CROWS[y:y + 25]), compression="group4")) for y in range(0, CH, 25)]
add("ccitt_g4_strips_whiteiszero_fillorder2.tif",
    build(base_tags(CW, CH, 1, 1, 0, 4, rps=25, extra={266: (SHORT, [2])}), [reverse_bits(s) for s in wiz_strips]),
    **decoded("Grey", 1, C_INVERTED_RGBA, **ccitt_size))

# Tiles: each encoded on its own, as a tiled writer would.
TW, TH = 64, 48
tile_rows = [[1 if ((x // 5 + y // 3) % 3 == 0) != (x * y % 11 == 0) else 0 for x in range(TW)] for y in range(40)]
one_tile = strip_of(pillow(bitmap_image(TW, tile_rows + [[1] * TW] * (TH - 40)), compression="group4"))
add("ccitt_g4_one_tile.tif",
    build(base_tags(TW, 40, 1, 1, 1, 4, extra={322: (LONG, [TW]), 323: (LONG, [TH])}), [one_tile], tiled=True),
    outcome="encoded", colour="Grey", bitsPerComponent=1, hasAlpha=False, ccitt=ccitt_params(-1, True, False, False),
    rgbaSha256=sha256(grey_rgba([b for r in tile_rows for b in r], 1)), width=TW, height=40)

wide = [[1 if (x * 3 + y * 5) % 17 < 6 else 0 for x in range(100)] for y in range(40)]
tiles = []
for ty in range(0, 40, 32):
    for tx in range(0, 100, 32):
        block = [[(wide[y][x] if x < 100 and y < 40 else 0) for x in range(tx, tx + 32)] for y in range(ty, ty + 32)]
        tiles.append(strip_of(pillow(bitmap_image(32, block), compression="group4")))
add("ccitt_g4_tiles.tif",
    build(base_tags(100, 40, 1, 1, 1, 4, extra={322: (LONG, [32]), 323: (LONG, [32])}), tiles, tiled=True),
    **decoded("Grey", 1, grey_rgba([b for r in wide for b in r], 1), width=100, height=40))

# ---------------------------------------------------------------------------------------------
# Crafted: byte order, BigTIFF, predictor, 16 bits
# ---------------------------------------------------------------------------------------------

RGB_LIST = list(RGB)
GREY_LIST = list(GREY)
RGB16 = sixteen(RGB_LIST, 11)


def crafted(name, samples, spp, bits, photometric, compression_code, compress, expect, *, extra=None,
            rps=None, tile=None, planar=False, predictor=False, big_endian=False, bigtiff=False,
            fill_order2=False, cross_check=False, width=W, height=H):
    tags = base_tags(width, height, bits, spp, photometric, compression_code, rps=rps if not tile else None, extra=extra)
    if tile:
        tags[322] = (LONG, [tile[0]])
        tags[323] = (LONG, [tile[1]])
    if planar:
        tags[284] = (SHORT, [2])
    if predictor:
        tags[317] = (SHORT, [2])
    if fill_order2:
        tags[266] = (SHORT, [2])
    chunks = chunks_of(samples, width, height, spp, bits, compress, rps=rps, tile=tile, planar=planar,
                       predictor=predictor, big_endian=big_endian, fill_order2=fill_order2)
    data = build(tags, chunks, big_endian=big_endian, bigtiff=bigtiff, tiled=tile is not None)
    if cross_check:
        check(data, bytes.fromhex(expect.pop("_rgba")))
    else:
        expect.pop("_rgba", None)
    add(name, data, **expect)


def with_rgba(expect, rgba_bytes):
    expect["_rgba"] = rgba_bytes.hex()
    return expect


crafted("be_rgb_none_strips.tif", RGB_LIST, 3, 8, 2, 1, none, with_rgba(decoded("Rgb", 8, RGB_RGBA), RGB_RGBA),
        rps=5, big_endian=True, cross_check=True)
crafted("be_grey16_deflate_predictor.tif", GREY16, 1, 16, 1, 8, deflate, decoded("Grey", 8, GREY_RGBA),
        rps=7, predictor=True, big_endian=True)
crafted("grey16_lzw_predictor.tif", GREY16, 1, 16, 1, 5, lzw, decoded("Grey", 8, GREY_RGBA), rps=6, predictor=True)
crafted("rgb16_none.tif", RGB16, 3, 16, 2, 1, none, decoded("Rgb", 8, RGB_RGBA))
crafted("be_rgb16_lzw_predictor.tif", RGB16, 3, 16, 2, 5, lzw, decoded("Rgb", 8, RGB_RGBA),
        rps=9, predictor=True, big_endian=True)
crafted("rgb8_deflate_predictor.tif", RGB_LIST, 3, 8, 2, 32946, deflate,
        with_rgba(decoded("Rgb", 8, RGB_RGBA), RGB_RGBA), rps=8, predictor=True, cross_check=True)
crafted("rgb8_lzw.tif", RGB_LIST, 3, 8, 2, 5, lzw, with_rgba(decoded("Rgb", 8, RGB_RGBA), RGB_RGBA),
        rps=11, cross_check=True)
crafted("bigtiff_rgb_deflate.tif", RGB_LIST, 3, 8, 2, 8, deflate, decoded("Rgb", 8, RGB_RGBA), rps=6, bigtiff=True)
crafted("bigtiff_be_grey_lzw.tif", GREY_LIST, 1, 8, 1, 5, lzw, decoded("Grey", 8, GREY_RGBA),
        rps=4, bigtiff=True, big_endian=True)

# A large LZW strip, long enough to fill the code table and need clear codes.
BIG_W, BIG_H = 300, 200
big_rgb = list(photo_rgb(BIG_W, BIG_H, seed=5))
crafted("rgb8_lzw_large.tif", big_rgb, 3, 8, 2, 5, lzw,
        with_rgba(decoded("Rgb", 8, rgba(big_rgb), width=BIG_W, height=BIG_H), rgba(big_rgb)),
        cross_check=True, width=BIG_W, height=BIG_H)

# ---------------------------------------------------------------------------------------------
# Crafted: tiles and planar
# ---------------------------------------------------------------------------------------------

crafted("tiles_rgb_deflate.tif", RGB_LIST, 3, 8, 2, 8, deflate, with_rgba(decoded("Rgb", 8, RGB_RGBA), RGB_RGBA),
        tile=(16, 16), cross_check=True)
crafted("tiles_grey_none.tif", GREY_LIST, 1, 8, 1, 1, none, decoded("Grey", 8, GREY_RGBA), tile=(16, 16))
crafted("tiles_bilevel_packbits.tif", BILEVEL, 1, 1, 1, 32773, packbits, decoded("Grey", 1, BILEVEL_RGBA), tile=(16, 16))
GREY4 = low_bits(GREY_LIST, 4)
crafted("tiles_grey4_odd_width.tif", GREY4, 1, 4, 1, 1, none, decoded("Grey", 4, grey_rgba(GREY4, 4)), tile=(3, 5))
crafted("tiles_rgb16_lzw_predictor.tif", RGB16, 3, 16, 2, 5, lzw, decoded("Rgb", 8, RGB_RGBA), tile=(16, 32), predictor=True)

RGBA_SAMPLES = [v for p in range(W * H) for v in (RGB[3 * p], RGB[3 * p + 1], RGB[3 * p + 2], ALPHA[p])]
RGBA_EXPECT = rgba(RGB_LIST, ALPHA)
crafted("tiles_planar_rgba_lzw.tif", RGBA_SAMPLES, 4, 8, 2, 5, lzw, decoded("Rgb", 8, RGBA_EXPECT, alpha=True),
        extra={338: (SHORT, [2])}, tile=(16, 16), planar=True)
crafted("planar_rgb_none.tif", RGB_LIST, 3, 8, 2, 1, none, with_rgba(decoded("Rgb", 8, RGB_RGBA), RGB_RGBA),
        rps=4, planar=True, cross_check=True)
crafted("planar_rgba_deflate_predictor.tif", RGBA_SAMPLES, 4, 8, 2, 8, deflate, decoded("Rgb", 8, RGBA_EXPECT, alpha=True),
        extra={338: (SHORT, [2])}, rps=10, planar=True, predictor=True)
crafted("be_planar_cmyk_packbits.tif", list(CMYK), 4, 8, 5, 32773, packbits, decoded("Cmyk", 8, cmyk=CMYK),
        rps=6, planar=True, big_endian=True)

# ---------------------------------------------------------------------------------------------
# Crafted: alpha and extra samples
# ---------------------------------------------------------------------------------------------

PREMULTIPLIED = [(RGB[3 * p + c] * ALPHA[p] + 127) // 255 for p in range(W * H) for c in range(3)]
crafted("rgba_associated_none.tif",
        [v for p in range(W * H) for v in PREMULTIPLIED[3 * p:3 * p + 3] + [ALPHA[p]]], 4, 8, 2, 1, none,
        decoded("Rgb", 8, rgba(unpremultiply(PREMULTIPLIED, ALPHA, 3), ALPHA), alpha=True), extra={338: (SHORT, [1])})

GREY_PREMULTIPLIED = [(GREY[p] * ALPHA[p] + 127) // 255 for p in range(W * H)]
crafted("grey_alpha_associated_deflate.tif", [v for p in range(W * H) for v in (GREY_PREMULTIPLIED[p], ALPHA[p])],
        2, 8, 1, 8, deflate, decoded("Grey", 8, grey_rgba(unpremultiply(GREY_PREMULTIPLIED, ALPHA, 1), 8, ALPHA), alpha=True),
        extra={338: (SHORT, [1])}, rps=5)

ALPHA16 = sixteen(list(ALPHA), 21)
PREMULTIPLIED16 = sixteen(PREMULTIPLIED, 23)
crafted("be_rgba16_associated_lzw.tif",
        [v for p in range(W * H) for v in PREMULTIPLIED16[3 * p:3 * p + 3] + [ALPHA16[p]]], 4, 16, 2, 5, lzw,
        decoded("Rgb", 8, rgba(unpremultiply(PREMULTIPLIED, ALPHA, 3), ALPHA), alpha=True),
        extra={338: (SHORT, [1])}, big_endian=True, rps=8)

SKIPPED = noise(W * H, 31)
crafted("rgb_unspecified_then_alpha.tif",
        [v for p in range(W * H) for v in (RGB[3 * p], RGB[3 * p + 1], RGB[3 * p + 2], SKIPPED[p], ALPHA[p])], 5, 8, 2, 8,
        deflate, decoded("Rgb", 8, RGBA_EXPECT, alpha=True), extra={338: (SHORT, [0, 2])}, rps=9)
crafted("rgb_unspecified_extra.tif",
        [v for p in range(W * H) for v in (RGB[3 * p], RGB[3 * p + 1], RGB[3 * p + 2], SKIPPED[p])], 4, 8, 2, 1, none,
        decoded("Rgb", 8, RGB_RGBA), extra={338: (SHORT, [0])})
crafted("planar_rgb_unspecified_alpha.tif",
        [v for p in range(W * H) for v in (RGB[3 * p], RGB[3 * p + 1], RGB[3 * p + 2], SKIPPED[p], ALPHA[p])], 5, 8, 2, 1,
        none, decoded("Rgb", 8, RGBA_EXPECT, alpha=True), extra={338: (SHORT, [0, 2])}, rps=7, planar=True)

# ---------------------------------------------------------------------------------------------
# Crafted: grey polarity and depth, palettes, fill order, YCbCr, CMYK
# ---------------------------------------------------------------------------------------------

crafted("grey8_whiteiszero.tif", [255 - v for v in GREY_LIST], 1, 8, 0, 1, none,
        with_rgba(decoded("Grey", 8, GREY_RGBA), GREY_RGBA), cross_check=True)
crafted("grey4_whiteiszero_lzw.tif", [15 - v for v in GREY4], 1, 4, 0, 5, lzw, decoded("Grey", 4, grey_rgba(GREY4, 4)), rps=7)
crafted("bilevel_whiteiszero_none.tif", [1 - v for v in BILEVEL], 1, 1, 0, 1, none,
        with_rgba(decoded("Grey", 1, BILEVEL_RGBA), BILEVEL_RGBA), cross_check=True)
crafted("be_grey16_whiteiszero_none.tif", [65535 - v for v in GREY16], 1, 16, 0, 1, none, decoded("Grey", 8, GREY_RGBA),
        big_endian=True)
GREY2 = low_bits(GREY_LIST, 2)
crafted("grey2_none.tif", GREY2, 1, 2, 1, 1, none, with_rgba(decoded("Grey", 2, grey_rgba(GREY2, 2)), grey_rgba(GREY2, 2)),
        rps=5, cross_check=True)
crafted("grey4_packbits.tif", GREY4, 1, 4, 1, 32773, packbits,
        with_rgba(decoded("Grey", 4, grey_rgba(GREY4, 4)), grey_rgba(GREY4, 4)), cross_check=True)


def colour_map(bits):
    count = 1 << bits
    # Low bytes differ from high bytes, so a decoder reading the wrong byte fails.
    channels = [[((i * 97 + c * 61) & 0xFF) << 8 | ((i * 13 + 200) & 0xFF) for i in range(count)] for c in range(3)]
    flat = [v for channel in channels for v in channel]
    rgb_palette = [channels[c][i] >> 8 for i in range(count) for c in range(3)]
    return flat, rgb_palette


for bits, compression_code, compress, cname in ((1, 1, none, "none"), (2, 5, lzw, "lzw"), (4, 8, deflate, "deflate"), (8, 1, none, "none")):
    flat, rgb_palette = colour_map(bits)
    indexes = low_bits(GREY_LIST, bits)
    expect = palette_rgba(indexes, rgb_palette)
    crafted(f"palette{bits}_{cname}.tif", indexes, 1, bits, 3, compression_code, compress,
            with_rgba(decoded("Indexed", bits, expect), expect), extra={320: (SHORT, flat)}, rps=6, cross_check=True)

crafted("fillorder2_bilevel_none.tif", BILEVEL, 1, 1, 1, 1, none, decoded("Grey", 1, BILEVEL_RGBA), fill_order2=True)
crafted("fillorder2_grey_lzw.tif", GREY_LIST, 1, 8, 1, 5, lzw, decoded("Grey", 8, GREY_RGBA), rps=8, fill_order2=True)

YCBCR = [v for p in range(W * H) for v in (GREY[p], RGB[3 * p + 1], RGB[3 * p + 2])]
YCBCR_RGBA = rgba(ycbcr_to_rgb(YCBCR))
crafted("ycbcr_none.tif", YCBCR, 3, 8, 6, 1, none, decoded("Rgb", 8, YCBCR_RGBA), extra={530: (SHORT, [1, 1])})
crafted("ycbcr_deflate.tif", YCBCR, 3, 8, 6, 8, deflate, decoded("Rgb", 8, YCBCR_RGBA), extra={530: (SHORT, [1, 1])}, rps=8)

CMYK16 = sixteen(list(CMYK), 41)
crafted("cmyk16_deflate.tif", CMYK16, 4, 16, 5, 8, deflate, decoded("Cmyk", 8, cmyk=CMYK), rps=12)

# ---------------------------------------------------------------------------------------------
# Crafted: tags and metadata
# ---------------------------------------------------------------------------------------------

grey_strips = chunks_of(GREY_LIST, W, H, 1, 8, none)
add("resolution_centimetre.tif",
    build(base_tags(W, H, 8, 1, 1, 1, extra={282: (RATIONAL, [(11811, 100)]), 283: (RATIONAL, [(5906, 50)]), 296: (SHORT, [3])}), grey_strips),
    **decoded("Grey", 8, GREY_RGBA, resolution=[118.11, 118.12, "PixelsPerCentimetre"]))
add("resolution_aspect_ratio.tif",
    build(base_tags(W, H, 8, 1, 1, 1, extra={282: (RATIONAL, [(2, 1)]), 283: (RATIONAL, [(1, 1)]), 296: (SHORT, [1])}), grey_strips),
    **decoded("Grey", 8, GREY_RGBA, resolution=[2, 1, "AspectRatio"]))
add("no_bytecounts_none.tif", build(base_tags(W, H, 8, 1, 1, 1), grey_strips, counts=False), **decoded("Grey", 8, GREY_RGBA))
add("rowsperstrip_max.tif", build(base_tags(W, H, 8, 1, 1, 1, rps=0xFFFFFFFF), grey_strips), **decoded("Grey", 8, GREY_RGBA))

exif_tags = base_tags(W, H, 8, 1, 1, 1, extra={271: (ASCII, "Acme"), 272: (ASCII, "TiffScan 200"),
                                               282: (RATIONAL, [(200, 1)]), 283: (RATIONAL, [(200, 1)]), 296: (SHORT, [2])})
add("exif.tif",
    build(exif_tags, grey_strips, exif={0x9003: (ASCII, "2024:03:15 10:30:00"), 0x8827: (SHORT, [200])}),
    **decoded("Grey", 8, GREY_RGBA, resolution=[200, 200, "PixelsPerInch"],
              exif={"Make": "Acme", "Model": "TiffScan 200", "DateTimeOriginal": "2024:03:15 10:30:00", "ISOSpeedRatings": 200}))

# ---------------------------------------------------------------------------------------------
# Unsupported
# ---------------------------------------------------------------------------------------------

rgb_strip = chunks_of(RGB_LIST, W, H, 3, 8, none)


def unsupported(name, tags, chunks, **kw):
    add(name, build(tags, chunks, **kw), outcome="unsupported")


unsupported("jpeg_compression.tif", base_tags(W, H, 8, 3, 6, 7), [b"\xff\xd8\xff\xdb" + bytes(60)])
unsupported("old_jpeg_compression.tif", base_tags(W, H, 8, 3, 6, 6), [bytes(64)])
unsupported("jpeg2000_compression.tif", base_tags(W, H, 8, 3, 2, 34712), [bytes(64)])
unsupported("float32.tif", base_tags(W, H, 32, 1, 1, 1, extra={339: (SHORT, [3])}), [bytes(W * H * 4)])
unsupported("signed16.tif", base_tags(W, H, 16, 1, 1, 1, extra={339: (SHORT, [2])}), [bytes(W * H * 2)])
unsupported("old_style_lzw.tif", base_tags(W, H, 8, 1, 1, 5), [b"\x00\x01" + bytes(40)])
unsupported("predictor_float.tif", base_tags(W, H, 8, 3, 2, 8, extra={317: (SHORT, [3])}), [deflate(rgb_strip[0])])
unsupported("predictor_4bit.tif", base_tags(W, H, 4, 1, 1, 8, extra={317: (SHORT, [2])}), [deflate(bytes(19 * H))])
unsupported("cielab.tif", base_tags(W, H, 8, 3, 8, 1), rgb_strip)
unsupported("palette16.tif", base_tags(W, H, 16, 1, 3, 1, extra={320: (SHORT, [0] * 3)}), [bytes(W * H * 2)])
unsupported("ycbcr_subsampled.tif", base_tags(W, H, 8, 3, 6, 1), rgb_strip)
unsupported("rgb_4bit.tif", base_tags(W, H, 4, 3, 2, 1), [bytes((W * 12 + 7) // 8 * H)])
unsupported("inkset_not_cmyk.tif", base_tags(W, H, 8, 4, 5, 1, extra={332: (SHORT, [2])}), [CMYK])
unsupported("mixed_depths.tif", {**base_tags(W, H, 8, 3, 2, 1), 258: (SHORT, [8, 8, 16])}, rgb_strip)

# ---------------------------------------------------------------------------------------------
# Corrupt and beyond limits
# ---------------------------------------------------------------------------------------------

def corrupt(name, data):
    add(name, data, outcome="corrupt")


lzw_strips = chunks_of(RGB_LIST, W, H, 3, 8, lzw, rps=8)
lzw_tags = base_tags(W, H, 8, 3, 2, 5, rps=8)
corrupt("strip_past_end.tif", build(lzw_tags, lzw_strips, counts=[len(c) for c in lzw_strips[:-1]] + [len(lzw_strips[-1]) + 10_000]))
corrupt("strip_offset_outside.tif", build(lzw_tags, lzw_strips, offsets=[8, 10 ** 6, 20]))
corrupt("missing_bytecounts_lzw.tif", build(lzw_tags, lzw_strips, counts=False))
corrupt("short_uncompressed.tif", build(base_tags(W, H, 8, 3, 2, 1), [rgb_strip[0][:-30]]))
corrupt("short_lzw.tif", build(base_tags(W, H, 8, 3, 2, 5), [lzw(rgb_strip[0][:-W * 3])]))
corrupt("short_deflate.tif", build(base_tags(W, H, 8, 3, 2, 8), [deflate(rgb_strip[0][:-W * 3])]))
corrupt("short_packbits.tif", build(base_tags(W, H, 8, 3, 2, 32773), [packbits(rgb_strip[0][:-W * 3])]))
corrupt("bad_deflate.tif", build(base_tags(W, H, 8, 3, 2, 8), [b"\x78\x9c" + bytes(range(200))]))
corrupt("missing_photometric.tif", build({k: v for k, v in base_tags(W, H, 8, 3, 2, 1).items() if k != 262}, rgb_strip))
corrupt("missing_width.tif", build({k: v for k, v in base_tags(W, H, 8, 3, 2, 1).items() if k != 256}, rgb_strip))
corrupt("zero_rowsperstrip.tif", build(base_tags(W, H, 8, 3, 2, 1, rps=0), rgb_strip))
corrupt("too_few_offsets.tif", build(lzw_tags, lzw_strips[:2]))
corrupt("palette_without_colormap.tif", build(base_tags(W, H, 8, 1, 3, 1), grey_strips))
corrupt("ccitt_8bit.tif", build(base_tags(W, H, 8, 1, 1, 4), grey_strips))
corrupt("directory_outside.tif", b"II*\0" + struct.pack("<I", 10 ** 6) + bytes(64))

g4_strip_list = [strip_of(pillow(bitmap_image(CW, CROWS[y:y + 20]), compression="group4")) for y in range(0, CH, 20)]
damaged = list(g4_strip_list)
damaged[1] = bytes(len(damaged[1]) // 2) + damaged[1][len(damaged[1]) // 2:]
corrupt("ccitt_g4_strips_bad_code.tif", build(base_tags(CW, CH, 1, 1, 1, 4, rps=20), damaged))
cut = list(g4_strip_list)
cut[2] = cut[2][:len(cut[2]) // 3]
corrupt("ccitt_g4_strips_truncated.tif", build(base_tags(CW, CH, 1, 1, 1, 4, rps=20), cut))

add("huge_dimensions.tif", build(base_tags(100_000, 100_000, 8, 1, 1, 1), [bytes(16)]), outcome="limit")
add("huge_tile.tif", build(base_tags(8, 8, 8, 3, 2, 8, extra={322: (LONG, [65536]), 323: (LONG, [65536])}),
                           [deflate(bytes(64))], tiled=True), outcome="limit")

write_manifest(FOLDER, entries)
print(len(entries), "TIFF fixtures")
