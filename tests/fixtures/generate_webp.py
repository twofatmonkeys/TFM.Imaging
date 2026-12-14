"""WebP fixtures.

Lossless (VP8L) fixtures must decode bit-exactly, so their expected RGBA is computed from the
source pixels, never from a decoder. Pillow (libwebp) encodes most of them; a few are written
by the small VP8L writer below so that features libwebp's encoder may not pick on small images
(all 16 predictor modes, out of range palette indices, a palette transform that is not last,
2D distance codes, the colour cache, simple one-symbol codes) are covered for certain. Every
fixture that should decode is also decoded with Pillow here and must match its expected pixels,
which checks the crafted streams against libwebp.

Lossy fixtures (outcome "lossy") are compared with Pillow's decoder, libwebp, which is the
reference: the VP8 decoder is a port of libwebp and must match it bit for bit. That expected RGBA
is stored gzipped under expected/, and the alpha planes (ALPH chunks) are also checked directly
through the alpha decoder.
"""
import gzip
import io
import os
import struct

import PIL
from PIL import Image, TiffImagePlugin, features
from common import alpha_ramp, lcg, photo_rgb, rgba_from_rgb, sha256, write_bytes, write_manifest

FOLDER = "webp"
R = TiffImagePlugin.IFDRational
LIBWEBP = f"Pillow {PIL.__version__}, libwebp {features.version('webp')}"
entries = []


# ---------------------------------------------------------------------------------------------
# Container helpers

def le16(v):
    return struct.pack("<H", v)


def le24(v):
    return struct.pack("<I", v)[:3]


def le32(v):
    return struct.pack("<I", v)


def chunk(tag, payload):
    return tag + le32(len(payload)) + payload + (b"\0" if len(payload) & 1 else b"")


def riff(*chunks):
    body = b"WEBP" + b"".join(chunks)
    return b"RIFF" + le32(len(body)) + body


def vp8x(width, height, flags):
    return chunk(b"VP8X", bytes([flags, 0, 0, 0]) + le24(width - 1) + le24(height - 1))


def parse_chunks(data):
    """Top level chunks as (tag, payload offset, payload) tuples."""
    out = []
    pos = 12
    end = 8 + struct.unpack_from("<I", data, 4)[0]
    while pos + 8 <= end:
        tag = data[pos:pos + 4]
        size = struct.unpack_from("<I", data, pos + 4)[0]
        out.append((tag, pos + 8, data[pos + 8:pos + 8 + size]))
        pos += 8 + size + (size & 1)
    return out


def find_chunk(data, tag):
    for t, offset, payload in parse_chunks(data):
        if t == tag:
            return offset, payload
    raise AssertionError(f"no {tag} chunk")


def anmf_frames(data):
    """(x, y, width, height, sub-chunks) of each ANMF frame."""
    frames = []
    for tag, offset, payload in parse_chunks(data):
        if tag != b"ANMF":
            continue
        x = 2 * int.from_bytes(payload[0:3], "little")
        y = 2 * int.from_bytes(payload[3:6], "little")
        w = 1 + int.from_bytes(payload[6:9], "little")
        h = 1 + int.from_bytes(payload[9:12], "little")
        subs = []
        pos = 16
        while pos + 8 <= len(payload):
            size = struct.unpack_from("<I", payload, pos + 4)[0]
            subs.append((payload[pos:pos + 4], payload[pos + 8:pos + 8 + size]))
            pos += 8 + size + (size & 1)
        frames.append((x, y, w, h, subs))
    return frames


def encode(img, **kw):
    buf = io.BytesIO()
    img.save(buf, "WEBP", **kw)
    return buf.getvalue()


def pillow_rgba(data):
    """The first frame as Pillow (libwebp) decodes it, as RGBA bytes."""
    with Image.open(io.BytesIO(data)) as im:
        im.seek(0)
        return im.convert("RGBA").tobytes()


def first_transform(vp8l):
    """(type, colours) of the first transform of a VP8L stream, read from its fixed bit
    position after the 5-byte header, or (None, 0) when there is no transform."""
    bits = int.from_bytes(vp8l[5:8], "little")
    if not bits & 1:
        return None, 0
    kind = (bits >> 1) & 3
    colours = ((bits >> 3) & 0xFF) + 1 if kind == 3 else 0
    return kind, colours


def lossless_shape(data):
    """The colour model and bit depth TFM.Imaging returns for a still lossless file: indexed at
    the bundled depth when the colour indexing transform is applied last, otherwise RGB."""
    tags = {t: p for t, _, p in parse_chunks(data)}
    vp8l = tags[b"VP8L"]
    kind, colours = first_transform(vp8l)
    if kind == 3:
        depth = 1 if colours <= 2 else 2 if colours <= 4 else 4 if colours <= 16 else 8
        return "Indexed", depth
    return "Rgb", 8


def add(name, data, **expect):
    write_bytes(FOLDER, name, data)
    entries.append({"file": name, **expect})


def add_lossless(name, data, rgba, width, height, shape=None, check_pillow=True, **extra):
    """A fixture that must decode to exactly these RGBA pixels."""
    assert len(rgba) == width * height * 4
    if check_pillow == "rgb":
        decoded = pillow_rgba(data)
        assert all(decoded[i:i + 3] == rgba[i:i + 3] for i in range(0, len(rgba), 4)), f"{name}: Pillow's RGB differs"
    elif check_pillow:
        assert pillow_rgba(data) == rgba, f"{name}: Pillow does not decode to the source pixels"
    colour, depth = shape or lossless_shape(data)
    opaque = all(rgba[i] == 255 for i in range(3, len(rgba), 4))
    add(name, data, outcome="decoded", width=width, height=height, colour=colour, bitsPerComponent=depth,
        opaque=opaque, rgbaSha256=sha256(rgba), **extra)


def add_lossy(name, data, width, height, alph=None, alpha=None, **extra):
    """A lossy fixture, compared exactly with libwebp's decode of it. The ALPH chunk, if any, is
    described so its alpha plane can also be checked on its own. alpha replaces the alpha libwebp
    reports, for an animation whose canvas transparency Pillow drops (see anim_lossy)."""
    rgba = pillow_rgba(data)
    if alpha is not None:
        rgba = bytearray(rgba)
        rgba[3::4] = alpha
        rgba = bytes(rgba)
    expected = f"expected/{os.path.splitext(name)[0]}.rgba.gz"
    write_bytes(FOLDER, expected, gzip.compress(rgba, mtime=0))
    entry = {
        "outcome": "lossy",
        "lossy": {
            "width": width,
            "height": height,
            "rgba": expected,
            "rgbaSha256": sha256(rgba),
            "decodedBy": LIBWEBP + ", default options (fancy upsampling)",
            "tolerance": "exact: the VP8 decoder ports libwebp, including its fancy upsampling and YUV to RGB",
        },
    }
    if alph is not None:
        entry["alph"] = alph
    add(name, data, **entry, **extra)


def describe_alph(data, offset, payload, width, height, expected_alpha):
    header = payload[0]
    return {
        "offset": offset,
        "length": len(payload),
        "width": width,
        "height": height,
        "compression": header & 3,
        "filter": (header >> 2) & 3,
        "preprocessing": (header >> 4) & 3,
        "alphaSha256": sha256(expected_alpha),
    }


# ---------------------------------------------------------------------------------------------
# A minimal VP8L writer for crafted streams. Every Huffman code is "flat" over its whole
# alphabet (all symbols coded, lengths differing by at most one), which keeps the writer simple
# while still exercising canonical code construction with mixed lengths and two-level tables.

class BitWriter:
    def __init__(self):
        self.acc = 0
        self.n = 0
        self.out = bytearray()

    def put(self, value, nbits):
        self.acc |= (value & ((1 << nbits) - 1)) << self.n
        self.n += nbits
        while self.n >= 8:
            self.out.append(self.acc & 0xFF)
            self.acc >>= 8
            self.n -= 8

    def bytes(self):
        out = bytearray(self.out)
        if self.n:
            out.append(self.acc & 0xFF)
        return bytes(out)


CODE_LENGTH_ORDER = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15]


def flat_lengths(n):
    if n == 1:
        return [1]
    big = (n - 1).bit_length()
    short = (1 << big) - n
    return [big - 1] * short + [big] * (n - short)


def canonical(lengths):
    """symbol -> (code, length), canonical order: shorter first, then by symbol."""
    max_len = max(lengths)
    count = [0] * (max_len + 1)
    for length in lengths:
        if length:
            count[length] += 1
    next_code = [0] * (max_len + 2)
    code = 0
    for bits in range(1, max_len + 1):
        code = (code + (count[bits - 1] if bits > 1 else 0)) << 1
        next_code[bits] = code
    codes = {}
    for symbol, length in enumerate(lengths):
        if length:
            codes[symbol] = (next_code[length], length)
            next_code[length] += 1
    return codes


class Code:
    def __init__(self, lengths):
        self.codes = canonical(lengths)
        self.single = len(self.codes) == 1

    def write(self, w, symbol):
        if self.single:
            return
        code, length = self.codes[symbol]
        for i in reversed(range(length)):
            w.put((code >> i) & 1, 1)


def write_normal_code(w, lengths):
    used = sorted(set(lengths))
    cl = [0] * 19
    for symbol, length in zip(used, flat_lengths(len(used))):
        cl[symbol] = length
    last = max(i for i, s in enumerate(CODE_LENGTH_ORDER) if cl[s])
    count = max(4, last + 1)
    w.put(0, 1)
    w.put(count - 4, 4)
    for i in range(count):
        w.put(cl[CODE_LENGTH_ORDER[i]], 3)
    w.put(0, 1)  # max_symbol is the whole alphabet
    cl_code = Code(cl)
    for length in lengths:
        cl_code.write(w, length)
    return Code(lengths)


def write_simple_code(w, symbols):
    """A simple code of one or two symbols; the first is written with 8 bits unless it is 0 or 1."""
    w.put(1, 1)
    w.put(len(symbols) - 1, 1)
    first = symbols[0]
    if first < 2:
        w.put(0, 1)
        w.put(first, 1)
    else:
        w.put(1, 1)
        w.put(first, 8)
    if len(symbols) == 2:
        w.put(symbols[1], 8)
    lengths = [0] * 256
    for s in symbols:
        lengths[s] = 1
    return Code(lengths)


def prefix_encode(value):
    """(symbol, extra bit count, extra bits) for a length or distance value from 1."""
    d = value - 1
    if d < 4:
        return d, 0, 0
    high = d.bit_length() - 1
    second = (d >> (high - 1)) & 1
    extra_bits = high - 1
    return 2 * high + second, extra_bits, d & ((1 << extra_bits) - 1)


DISTANCE_MAP = [
    (0, 1), (1, 0), (1, 1), (-1, 1), (0, 2), (2, 0), (1, 2), (-1, 2), (2, 1), (-2, 1), (2, 2), (-2, 2),
    (0, 3), (3, 0), (1, 3), (-1, 3), (3, 1), (-3, 1), (2, 3), (-2, 3), (3, 2), (-3, 2), (0, 4), (4, 0),
    (1, 4), (-1, 4), (4, 1), (-4, 1), (3, 3), (-3, 3), (2, 4), (-2, 4), (4, 2), (-4, 2), (0, 5), (3, 4),
    (-3, 4), (4, 3), (-4, 3), (5, 0), (1, 5), (-1, 5), (5, 1), (-5, 1), (2, 5), (-2, 5), (5, 2), (-5, 2),
    (4, 4), (-4, 4), (3, 5), (-3, 5), (5, 3), (-5, 3), (0, 6), (6, 0), (1, 6), (-1, 6), (6, 1), (-6, 1),
    (2, 6), (-2, 6), (6, 2), (-6, 2), (4, 5), (-4, 5), (5, 4), (-5, 4), (3, 6), (-3, 6), (6, 3), (-6, 3),
    (0, 7), (7, 0), (1, 7), (-1, 7), (5, 5), (-5, 5), (7, 1), (-7, 1), (4, 6), (-4, 6), (6, 4), (-6, 4),
    (2, 7), (-2, 7), (7, 2), (-7, 2), (3, 7), (-3, 7), (7, 3), (-7, 3), (5, 6), (-5, 6), (6, 5), (-6, 5),
    (8, 0), (4, 7), (-4, 7), (7, 4), (-7, 4), (8, 1), (8, 2), (6, 6), (-6, 6), (8, 3), (5, 7), (-5, 7),
    (7, 5), (-7, 5), (8, 4), (6, 7), (-6, 7), (7, 6), (-7, 6), (8, 5), (7, 7), (-7, 7), (8, 6), (8, 7),
]
assert len(DISTANCE_MAP) == 120


def plane_distance(code, width):
    xi, yi = DISTANCE_MAP[code - 1]
    return max(1, xi + yi * width)


def cache_index(argb, bits):
    return ((argb * 0x1E35A7BD) & 0xFFFFFFFF) >> (32 - bits)


def tokens_for(pixels, width, cache_bits=0, copies=False):
    """Encodes pixels as literals, backward references (2D codes preferred, linear otherwise) and
    colour cache hits, tracking the cache exactly as a decoder fills it."""
    cache = [0] * (1 << cache_bits) if cache_bits else None
    tokens = []
    pos = 0
    use_linear = False
    while pos < len(pixels):
        best_len, best_dist = 0, 0
        if copies:
            for dist in sorted({1, 2, width - 1, width, width + 1, 2 * width, 3 * width + 2, 17}):
                if dist < 1 or dist > pos:
                    continue
                n = 0
                while pos + n < len(pixels) and n < 4096 and pixels[pos + n] == pixels[pos + n - dist]:
                    n += 1
                if n > best_len:
                    best_len, best_dist = n, dist
        if best_len >= 3:
            code = next((c for c in range(1, 121) if plane_distance(c, width) == best_dist), None)
            # Alternate the two forms so both are covered when a 2D code exists.
            if code is None or use_linear:
                code = best_dist + 120
            use_linear = not use_linear
            tokens.append(("copy", best_len, code))
            for p in pixels[pos:pos + best_len]:
                if cache is not None:
                    cache[cache_index(p, cache_bits)] = p
            pos += best_len
            continue
        p = pixels[pos]
        if cache is not None and cache[cache_index(p, cache_bits)] == p and pos % 3 != 0:
            tokens.append(("cache", cache_index(p, cache_bits)))
        else:
            tokens.append(("lit", p))
        if cache is not None:
            cache[cache_index(p, cache_bits)] = p
        pos += 1
    return tokens


def write_image(w, tokens, cache_bits=0, level0=False, simple=None):
    """An entropy-coded image: colour cache flag, (no) meta codes, five codes, then the tokens.
    With simple, the five codes are simple codes of the given symbol lists."""
    if cache_bits:
        w.put(1, 1)
        w.put(cache_bits, 4)
    else:
        w.put(0, 1)
    if level0:
        w.put(0, 1)
    if simple is not None:
        codes = [write_simple_code(w, s) for s in simple]
    else:
        green = 256 + 24 + ((1 << cache_bits) if cache_bits else 0)
        codes = [write_normal_code(w, flat_lengths(n)) for n in (green, 256, 256, 256, 40)]
    g, r, b, a, d = codes
    for token in tokens:
        if token[0] == "lit":
            p = token[1]
            g.write(w, (p >> 8) & 0xFF)
            r.write(w, (p >> 16) & 0xFF)
            b.write(w, p & 0xFF)
            a.write(w, p >> 24)
        elif token[0] == "cache":
            g.write(w, 280 + token[1])
        else:
            _, length, code = token
            symbol, nbits, extra = prefix_encode(length)
            g.write(w, 256 + symbol)
            w.put(extra, nbits)
            symbol, nbits, extra = prefix_encode(code)
            d.write(w, symbol)
            w.put(extra, nbits)


def vp8l_header(w, width, height, alpha=True):
    w.put(0x2F, 8)
    w.put(width - 1, 14)
    w.put(height - 1, 14)
    w.put(1 if alpha else 0, 1)
    w.put(0, 3)


def lossless_file(payload):
    return riff(chunk(b"VP8L", payload))


# Per channel arithmetic, written from RFC 9649 independently of the C# decoder.

def channels(p):
    return [(p >> s) & 0xFF for s in (24, 16, 8, 0)]


def pack(c):
    return (c[0] << 24) | (c[1] << 16) | (c[2] << 8) | c[3]


def add_px(a, b):
    return pack([(x + y) & 0xFF for x, y in zip(channels(a), channels(b))])


def sub_px(a, b):
    return pack([(x - y) & 0xFF for x, y in zip(channels(a), channels(b))])


def avg2(a, b):
    return pack([(x + y) // 2 for x, y in zip(channels(a), channels(b))])


def clamp(v):
    return 0 if v < 0 else 255 if v > 255 else v


def select(left, top, top_left):
    p = [l + t - tl for l, t, tl in zip(channels(left), channels(top), channels(top_left))]
    p_left = sum(abs(e - l) for e, l in zip(p, channels(left)))
    p_top = sum(abs(e - t) for e, t in zip(p, channels(top)))
    return left if p_left < p_top else top


def clamp_full(a, b, c):
    return pack([clamp(x + y - z) for x, y, z in zip(channels(a), channels(b), channels(c))])


def clamp_half(a, b):
    def half(x, y):
        d = x - y
        return clamp(x + (int(d / 2)))
    return pack([half(x, y) for x, y in zip(channels(a), channels(b))])


def predict(mode, left, top, top_right, top_left):
    return {
        1: lambda: left,
        2: lambda: top,
        3: lambda: top_right,
        4: lambda: top_left,
        5: lambda: avg2(avg2(left, top_right), top),
        6: lambda: avg2(left, top_left),
        7: lambda: avg2(left, top),
        8: lambda: avg2(top_left, top),
        9: lambda: avg2(top, top_right),
        10: lambda: avg2(avg2(left, top_left), avg2(top, top_right)),
        11: lambda: select(left, top, top_left),
        12: lambda: clamp_full(left, top, top_left),
        13: lambda: clamp_half(avg2(left, top), top_left),
    }.get(mode, lambda: 0xFF000000)()


def forward_predictor(pixels, width, height, bits, modes):
    tiles = (width + (1 << bits) - 1) >> bits
    out = []
    for y in range(height):
        for x in range(width):
            p = pixels[y * width + x]
            if y == 0:
                pred = 0xFF000000 if x == 0 else pixels[x - 1]
            elif x == 0:
                pred = pixels[(y - 1) * width]
            else:
                top = pixels[(y - 1) * width + x]
                top_right = pixels[(y - 1) * width + x + 1] if x + 1 < width else pixels[y * width]
                pred = predict(modes[(y >> bits) * tiles + (x >> bits)], pixels[y * width + x - 1], top,
                               top_right, pixels[(y - 1) * width + x - 1])
            out.append(sub_px(p, pred))
    return out


def delta(t, c):
    t = t - 256 if t > 127 else t
    c = c - 256 if c > 127 else c
    return (t * c) >> 5


def forward_cross_colour(pixels, width, height, bits, multipliers):
    tiles = (width + (1 << bits) - 1) >> bits
    out = []
    for y in range(height):
        for x in range(width):
            a, r, g, b = channels(pixels[y * width + x])
            g2r, g2b, r2b = multipliers[(y >> bits) * tiles + (x >> bits)]
            new_r = (r - delta(g2r, g)) & 0xFF
            new_b = (b - delta(g2b, g) - delta(r2b, r)) & 0xFF
            out.append(pack([a, new_r, g, new_b]))
    return out


def forward_subtract_green(pixels):
    return [pack([a, (r - g) & 0xFF, g, (b - g) & 0xFF]) for a, r, g, b in map(channels, pixels)]


def rgba_bytes(pixels):
    out = bytearray()
    for p in pixels:
        a, r, g, b = channels(p)
        out += bytes((r, g, b, a))
    return bytes(out)


def noise_pixels(width, height, seed, alpha=True):
    n = lcg(seed)
    out = []
    for y in range(height):
        for x in range(width):
            r = (x * 9 + next(n) % 24) & 0xFF
            g = (y * 13 + next(n) % 16) & 0xFF
            b = ((x + y) * 5 + next(n) % 40) & 0xFF
            a = (255 - (x * 7 + y * 3) % 200) if alpha else 255
            out.append(pack([a, r, g, b]))
    return out


def palette_deltas(palette):
    prev = 0
    out = []
    for p in palette:
        out.append(sub_px(p, prev))
        prev = p
    return out


def bundle(indices, width, height, bits):
    per = 1 << bits
    depth = 8 >> bits
    packed_width = (width + per - 1) // per
    out = []
    for y in range(height):
        for k in range(packed_width):
            v = 0
            for f in range(per):
                x = k * per + f
                if x < width:
                    v |= indices[y * width + x] << (f * depth)
            out.append(0xFF000000 | (v << 8))
    return out, packed_width


# ---------------------------------------------------------------------------------------------
# Crafted lossless streams

def crafted_predictor_all_modes():
    width, height, bits = 41, 13, 2
    pixels = noise_pixels(width, height, 7)
    tiles_w, tiles_h = (width + 3) >> 2, (height + 3) >> 2
    modes = [i % 16 for i in range(tiles_w * tiles_h)]
    assert set(modes) == set(range(16))
    w = BitWriter()
    vp8l_header(w, width, height)
    w.put(1, 1)
    w.put(0, 2)  # predictor
    w.put(bits - 2, 3)
    # The mode sub-image uses a colour cache, which sub-images may carry too.
    write_image(w, tokens_for([0xFF000000 | (m << 8) | 0x5A for m in modes], tiles_w, cache_bits=2), cache_bits=2)
    w.put(0, 1)
    write_image(w, tokens_for(forward_predictor(pixels, width, height, bits, modes), width), level0=True)
    return lossless_file(w.bytes()), rgba_bytes(pixels), width, height


def crafted_cross_colour_subtract_green():
    width, height, bits = 30, 11, 3
    pixels = noise_pixels(width, height, 11)
    tiles = ((width + 7) >> 3) * ((height + 7) >> 3)
    n = lcg(5)
    multipliers = [(next(n), next(n), next(n)) for _ in range(tiles)]
    w = BitWriter()
    vp8l_header(w, width, height)
    # Read order: subtract green, then cross colour; the decoder undoes cross colour first.
    w.put(1, 1)
    w.put(2, 2)
    w.put(1, 1)
    w.put(1, 2)
    w.put(bits - 2, 3)
    write_image(w, tokens_for([0xFF000000 | (r2b << 16) | (g2b << 8) | g2r for g2r, g2b, r2b in multipliers], tiles))
    w.put(0, 1)
    residual = forward_cross_colour(forward_subtract_green(pixels), width, height, bits, multipliers)
    write_image(w, tokens_for(residual, width), level0=True)
    return lossless_file(w.bytes()), rgba_bytes(pixels), width, height


def crafted_palette_out_of_range():
    """Three colours, so indices are bundled four to a pixel and index 3 is out of range, which
    must decode as transparent black."""
    width, height = 7, 5
    palette = [0xFF1020F0, 0x80FF8000, 0xFF00C040]
    indices = [(x * 3 + y * 2) % 4 for y in range(height) for x in range(width)]
    assert 3 in indices
    packed, packed_width = bundle(indices, width, height, 2)
    w = BitWriter()
    vp8l_header(w, width, height)
    w.put(1, 1)
    w.put(3, 2)
    w.put(len(palette) - 1, 8)
    write_image(w, tokens_for(palette_deltas(palette), len(palette)))
    w.put(0, 1)
    write_image(w, tokens_for(packed, packed_width), level0=True)
    full = palette + [0]
    return lossless_file(w.bytes()), rgba_bytes([full[i] for i in indices]), width, height


def crafted_palette_then_predictor():
    """Two colours bundled eight to a pixel, with a predictor over the bundled indices (read
    after the palette, so undone before the lookup at the narrow width)."""
    width, height, bits = 21, 9, 2
    palette = [0xFF202020, 0xFFE0D0C0]
    indices = [1 if (x // 3 + y) % 3 == 0 or x == y else 0 for y in range(height) for x in range(width)]
    packed, packed_width = bundle(indices, width, height, 3)
    tiles_w, tiles_h = (packed_width + 3) >> 2, (height + 3) >> 2
    modes = [(i * 5 + 1) % 14 for i in range(tiles_w * tiles_h)]
    w = BitWriter()
    vp8l_header(w, width, height, alpha=False)
    w.put(1, 1)
    w.put(3, 2)
    w.put(len(palette) - 1, 8)
    write_image(w, tokens_for(palette_deltas(palette), len(palette)))
    w.put(1, 1)
    w.put(0, 2)
    w.put(bits - 2, 3)
    write_image(w, tokens_for([0xFF000000 | (m << 8) for m in modes], tiles_w))
    w.put(0, 1)
    write_image(w, tokens_for(forward_predictor(packed, packed_width, height, bits, modes), packed_width), level0=True)
    return lossless_file(w.bytes()), rgba_bytes([palette[i] for i in indices]), width, height


def crafted_subtract_green_then_palette():
    """A 20 colour palette read after subtract green, so the palette lookup is not the last
    inverse transform and the image must come back as RGB, not indexed."""
    width, height = 19, 8
    n = lcg(23)
    stored = [pack([255 if i % 4 else 200, next(n), next(n), next(n)]) for i in range(20)]
    indices = [(x * 7 + y * 3) % 20 for y in range(height) for x in range(width)]

    def add_green(p):
        a, r, g, b = channels(p)
        return pack([a, (r + g) & 0xFF, g, (b + g) & 0xFF])

    w = BitWriter()
    vp8l_header(w, width, height)
    w.put(1, 1)
    w.put(2, 2)
    w.put(1, 1)
    w.put(3, 2)
    w.put(len(stored) - 1, 8)
    write_image(w, tokens_for(palette_deltas(stored), len(stored)))
    w.put(0, 1)
    write_image(w, tokens_for([0xFF000000 | (i << 8) for i in indices], width), level0=True)
    return lossless_file(w.bytes()), rgba_bytes([add_green(stored[i]) for i in indices]), width, height


def crafted_backrefs_cache():
    width, height = 23, 17
    base = noise_pixels(width, 2, 31)
    pixels = []
    for y in range(height):
        for x in range(width):
            if y < 2:
                pixels.append(base[y * width + x])
            elif y % 4 < 2 and x % 9 != 4:
                pixels.append(pixels[(y - 2) * width + x])
            else:
                # Runs of five and a small set of colours, for short copies and cache hits.
                pixels.append(base[(x // 5 + y) % 6] if x % 7 else base[(x * 3 + y) % len(base)])
    w = BitWriter()
    vp8l_header(w, width, height)
    w.put(0, 1)
    tokens = tokens_for(pixels, width, cache_bits=4, copies=True)
    kinds = {t[0] for t in tokens}
    assert kinds == {"lit", "copy", "cache"}, kinds
    assert any(t[0] == "copy" and t[2] <= 120 for t in tokens) and any(t[0] == "copy" and t[2] > 120 for t in tokens)
    write_image(w, tokens, cache_bits=4, level0=True)
    return lossless_file(w.bytes()), rgba_bytes(pixels), width, height


def crafted_simple_codes():
    """Every code is a simple code: green two symbols (one 8-bit first), the rest one symbol."""
    width, height = 9, 4
    colours = {0x40: 0xC8304020, 0x41: 0xC8304120}
    greens = [0x40 if (x + y) % 3 else 0x41 for y in range(height) for x in range(width)]
    w = BitWriter()
    vp8l_header(w, width, height)
    w.put(0, 1)
    tokens = [("lit", colours[g]) for g in greens]
    write_image(w, tokens, level0=True, simple=[[0x40, 0x41], [0x30], [0x20], [0xC8], [0]])
    return lossless_file(w.bytes()), rgba_bytes([colours[g] for g in greens]), width, height


def crafted_trivial_code():
    """One colour from one-symbol codes everywhere: no pixel reads a bit."""
    width, height = 6, 3
    w = BitWriter()
    vp8l_header(w, width, height, alpha=False)
    w.put(0, 1)
    write_image(w, [], level0=True, simple=[[0x99], [0x11], [0x22], [0xFF], [1]])
    return lossless_file(w.bytes()), rgba_bytes([0xFF119922] * (width * height)), width, height


def crafted_meta_codes():
    """Meta Huffman codes: an entropy image names groups 0, 2 and 3, so group 1 is in the stream
    but unused. Each group fixes red, blue and alpha with one-symbol codes, so a pixel decoded
    with the wrong group comes out the wrong colour."""
    width, height, bits = 14, 9, 2
    meta_w, meta_h = (width + 3) >> 2, (height + 3) >> 2
    ids = [(0, 2, 3, 0)[(i * 3) % 4] for i in range(meta_w * meta_h)]
    assert 1 not in ids and {0, 2, 3} <= set(ids)
    groups = [(0x10, 0x20, 0xFF), (0x11, 0x21, 0x80), (0x12, 0x22, 0xFE), (0x13, 0x23, 0x01)]
    n = lcg(41)
    greens = [next(n) for _ in range(width * height)]
    w = BitWriter()
    vp8l_header(w, width, height)
    w.put(0, 1)  # no transform
    w.put(0, 1)  # no colour cache
    w.put(1, 1)  # meta codes
    w.put(bits - 2, 3)
    write_image(w, tokens_for([0xFF000000 | (g << 8) for g in ids], meta_w))
    codes = []
    for r, b, a in groups:
        green = write_normal_code(w, flat_lengths(280))
        for symbol in (r, b, a):
            write_simple_code(w, [symbol])
        write_simple_code(w, [0])
        codes.append(green)
    pixels = []
    for y in range(height):
        for x in range(width):
            g = ids[(y >> bits) * meta_w + (x >> bits)]
            r, b, a = groups[g]
            green = greens[y * width + x]
            codes[g].write(w, green)
            pixels.append(pack([a, r, green, b]))
    return lossless_file(w.bytes()), rgba_bytes(pixels), width, height


def crafted_distance_clamp():
    """A two pixel wide image whose 2D distance code (-3, 1) works out below 1 and is clamped to 1."""
    width, height = 2, 5
    a, b, c = 0xFF102030, 0xFF405060, 0x80706050
    code = DISTANCE_MAP.index((-3, 1)) + 1
    assert DISTANCE_MAP[code - 1][0] + DISTANCE_MAP[code - 1][1] * width < 1
    w = BitWriter()
    vp8l_header(w, width, height)
    w.put(0, 1)
    write_image(w, [("lit", a), ("lit", b), ("copy", 5, code), ("lit", c), ("copy", 2, 3 + 120)], level0=True)
    return lossless_file(w.bytes()), rgba_bytes([a, b, b, b, b, b, b, c, b, b]), width, height


# ---------------------------------------------------------------------------------------------
# Crafted corrupt lossless streams (each would otherwise be well formed)

def corrupt_stream(kind):
    width, height = 4, 2
    w = BitWriter()
    vp8l_header(w, width, height)
    pixels = noise_pixels(width, height, 3)
    if kind == "cache_bits_12":
        w.put(0, 1)
        w.put(1, 1)
        w.put(12, 4)
    elif kind == "incomplete_code":
        w.put(0, 1)
        w.put(0, 1)
        w.put(0, 1)
        lengths = [0] * 280
        lengths[0] = lengths[1] = lengths[2] = 2  # three codes of length 2 leave one leaf open
        write_normal_code(w, lengths)
    elif kind == "repeated_transform":
        w.put(1, 1)
        w.put(2, 2)
        w.put(1, 1)
        w.put(2, 2)
    elif kind == "copy_before_start":
        w.put(0, 1)
        write_image(w, [("copy", 4, 125)] + [("lit", p) for p in pixels[4:]], level0=True)
    elif kind == "code_length_overrun":
        w.put(0, 1)
        w.put(0, 1)
        w.put(0, 1)
        # A code length code whose only symbol is 18 (11 to 138 zeros) runs past 280 symbols.
        w.put(0, 1)
        w.put(0, 4)
        for i in range(4):
            w.put(1 if CODE_LENGTH_ORDER[i] == 18 else 0, 3)
        w.put(0, 1)
        for _ in range(3):
            w.put(127, 7)
    if kind != "truncated":
        w.put(0, 32)
        return lossless_file(w.bytes())
    w.put(0, 1)
    write_image(w, tokens_for(pixels, width), level0=True)
    data = w.bytes()
    return lossless_file(data[:len(data) // 2])


# ---------------------------------------------------------------------------------------------
# Source images

W, H = 64, 48
photo = photo_rgb(W, H)
photo_alpha = alpha_ramp(W, H)


def rgb_image(rgb, w, h):
    return Image.frombytes("RGB", (w, h), rgb)


def rgba_image(rgba, w, h):
    return Image.frombytes("RGBA", (w, h), rgba)


def indexed_source(width, height, colours, seed, alpha_values=None):
    """An RGBA image using exactly the given number of colours in blocky patterns."""
    n = lcg(seed)
    palette = []
    while len(palette) < colours:
        c = (next(n), next(n), next(n), 255 if alpha_values is None else alpha_values[len(palette) % len(alpha_values)])
        if c not in palette:
            palette.append(c)
    out = bytearray()
    for y in range(height):
        for x in range(width):
            i = (x * 7 + (y // 2) * 3 + (x * y) % 7 + y * 64) % colours
            out += bytes(palette[i])
    assert len({bytes(out[i:i + 4]) for i in range(0, len(out), 4)}) == colours
    return bytes(out)


def camera_exif():
    exif = Image.Exif()
    exif[0x010F] = "Acme"
    exif[0x0110] = "TestCam 1000"
    exif[0x0112] = 1
    exif[0x011A] = R(72, 1)
    exif[0x011B] = R(72, 1)
    exif[0x0128] = 2
    sub = exif.get_ifd(0x8769)
    sub[0x829D] = R(28, 10)
    sub[0x9003] = "2024:03:15 10:30:00"
    return exif.tobytes()


def opaque_rgba(rgb):
    return rgba_from_rgb(rgb)


# ---------------------------------------------------------------------------------------------
# Lossless, encoded by libwebp through Pillow

photo_rgba = opaque_rgba(photo)
for name, method, quality in [("lossless_m0_q0.webp", 0, 0), ("lossless_m4_q75.webp", 4, 75), ("lossless_m6_q100.webp", 6, 100)]:
    data = encode(rgb_image(photo, W, H), lossless=True, method=method, quality=quality, exact=True)
    add_lossless(name, data, photo_rgba, W, H)

BW, BH = 192, 144
big = photo_rgb(BW, BH, seed=9)
add_lossless("lossless_large_m6.webp", encode(rgb_image(big, BW, BH), lossless=True, method=6, quality=100, exact=True),
             opaque_rgba(big), BW, BH)
add_lossless("lossless_large_m2.webp", encode(rgb_image(big, BW, BH), lossless=True, method=2, quality=50, exact=True),
             opaque_rgba(big), BW, BH)

with_alpha = rgba_from_rgb(photo, photo_alpha)
for name, method, quality in [("lossless_alpha_m1.webp", 1, 25), ("lossless_alpha_m5.webp", 5, 90)]:
    add_lossless(name, encode(rgba_image(with_alpha, W, H), lossless=True, method=method, quality=quality, exact=True),
                 with_alpha, W, H)

for colours, (pw, ph) in [(2, (61, 37)), (4, (61, 37)), (16, (45, 31)), (256, (64, 48))]:
    rgba = indexed_source(pw, ph, colours, seed=colours)
    add_lossless(f"palette_{colours}.webp", encode(rgba_image(rgba, pw, ph), lossless=True, method=4, exact=True),
                 rgba, pw, ph)

keyed = indexed_source(45, 31, 16, seed=77, alpha_values=[255, 255, 255, 0])
add_lossless("palette_16_transparent.webp", encode(rgba_image(keyed, 45, 31), lossless=True, method=4, exact=True),
             keyed, 45, 31)
one_clear = indexed_source(45, 31, 16, seed=79, alpha_values=[255] * 5 + [0] + [255] * 10)
add_lossless("palette_16_one_transparent.webp", encode(rgba_image(one_clear, 45, 31), lossless=True, method=4, exact=True),
             one_clear, 45, 31)
levels = indexed_source(37, 23, 8, seed=78, alpha_values=[255, 128, 0, 64])
add_lossless("palette_8_alpha_levels.webp", encode(rgba_image(levels, 37, 23), lossless=True, method=4, exact=True),
             levels, 37, 23)

single = bytes([30, 120, 200]) * (33 * 17)
add_lossless("single_colour.webp", encode(rgb_image(single, 33, 17), lossless=True, exact=True), opaque_rgba(single), 33, 17)

for name, (sw, sh) in [("one_pixel.webp", (1, 1)), ("one_row.webp", (53, 1)), ("one_column.webp", (1, 41))]:
    rgb = photo_rgb(sw, sh, seed=sw + sh)
    add_lossless(name, encode(rgb_image(rgb, sw, sh), lossless=True, method=6, quality=100, exact=True),
                 opaque_rgba(rgb), sw, sh)

# Crafted streams.
for name, build in [("crafted_predictor_all_modes.webp", crafted_predictor_all_modes),
                    ("crafted_cross_colour_subtract_green.webp", crafted_cross_colour_subtract_green),
                    ("crafted_palette_out_of_range.webp", crafted_palette_out_of_range),
                    ("crafted_palette_then_predictor.webp", crafted_palette_then_predictor),
                    ("crafted_subtract_green_then_palette.webp", crafted_subtract_green_then_palette),
                    ("crafted_backrefs_cache.webp", crafted_backrefs_cache),
                    ("crafted_simple_codes.webp", crafted_simple_codes),
                    ("crafted_trivial_code.webp", crafted_trivial_code),
                    ("crafted_meta_codes.webp", crafted_meta_codes),
                    ("crafted_distance_clamp.webp", crafted_distance_clamp)]:
    data, rgba, cw, ch = build()
    add_lossless(name, data, rgba, cw, ch)

# ---------------------------------------------------------------------------------------------
# Extended format: metadata chunks

exif_bytes = camera_exif()
exif_file = encode(rgb_image(photo, W, H), lossless=True, exact=True, exif=exif_bytes)
assert any(t == b"EXIF" for t, _, _ in parse_chunks(exif_file))
exif_expect = {"Make": "Acme", "Model": "TestCam 1000", "Orientation": 1, "FNumber": 2.8, "DateTimeOriginal": "2024:03:15 10:30:00"}
add_lossless("vp8x_exif.webp", exif_file, photo_rgba, W, H, exif=exif_expect)

# Some writers keep the JPEG style "Exif\0\0" prefix in the chunk; it must be skipped.
prefixed = riff(*[chunk(t, (b"Exif\0\0" + p) if t == b"EXIF" else p) for t, _, p in parse_chunks(exif_file)])
add_lossless("vp8x_exif_prefixed.webp", prefixed, photo_rgba, W, H, exif={"Make": "Acme"})

icc = b"\0\0\0\x18fake profile for tests\0\0"
xmp = b'<x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF/></x:xmpmeta>'
meta_file = encode(rgba_image(with_alpha, W, H), lossless=True, exact=True, icc_profile=icc, xmp=xmp)
tags = [t for t, _, _ in parse_chunks(meta_file)]
assert b"ICCP" in tags and b"XMP " in tags, tags
add_lossless("vp8x_icc_xmp.webp", meta_file, with_alpha, W, H)

# A VP8X file with an unknown chunk before the image and odd sized chunks needing a pad byte.
odd = riff(vp8x(W, H, 0), chunk(b"ZZZZ", b"odd"), chunk(b"VP8L", find_chunk(exif_file, b"VP8L")[1]), chunk(b"XYZW", b"x"))
add_lossless("vp8x_unknown_chunks.webp", odd, photo_rgba, W, H)

# Trailing bytes after the RIFF size are ignored.
add_lossless("trailing_data.webp", encode(rgb_image(photo, W, H), lossless=True, exact=True) + b"trailing", photo_rgba, W, H)

# ---------------------------------------------------------------------------------------------
# Animation: the first frame on its canvas

CW, CH = 48, 40


def framed(canvas_w, canvas_h, x0, y0, fw, fh, seed):
    """A canvas that is transparent black except an opaque photo rectangle."""
    inner = photo_rgb(fw, fh, seed=seed)
    out = bytearray(canvas_w * canvas_h * 4)
    for y in range(fh):
        for x in range(fw):
            o = ((y0 + y) * canvas_w + x0 + x) * 4
            i = (y * fw + x) * 3
            out[o:o + 3] = inner[i:i + 3]
            out[o + 3] = 255
    return bytes(out)


frame1 = framed(CW, CH, 10, 6, 24, 20, seed=41)
frame2 = framed(CW, CH, 4, 8, 30, 22, seed=42)
anim = encode(rgba_image(frame1, CW, CH), save_all=True, append_images=[rgba_image(frame2, CW, CH)],
              lossless=True, duration=[100, 100], loop=0)
fx, fy, fw, fh, _ = anmf_frames(anim)[0]
assert (fx, fy) != (0, 0) and (fw, fh) != (CW, CH), "libwebp did not crop the first frame; the offset path is not covered"
# libwebp leaves the VP8X alpha flag clear because every frame it stores is opaque, and Pillow
# then drops alpha, so only its RGB can be compared. The canvas around the frame is still
# transparent, as libwebp's animation decoder itself returns it.
add_lossless("anim_lossless_offset.webp", anim, frame1, CW, CH, shape=("Rgb", 8), check_pillow="rgb",
             firstFrame=[fx, fy, fw, fh])

full1 = opaque_rgba(photo_rgb(CW, CH, seed=43))
full2 = opaque_rgba(photo_rgb(CW, CH, seed=44))
anim_full = encode(rgba_image(full1, CW, CH), save_all=True, append_images=[rgba_image(full2, CW, CH)],
                   lossless=True, duration=[50, 50], loop=1)
fx, fy, fw, fh, subs = anmf_frames(anim_full)[0]
assert (fx, fy, fw, fh) == (0, 0, CW, CH)
add_lossless("anim_lossless_full_frame.webp", anim_full, full1, CW, CH,
             shape=lossless_shape(riff(chunk(b"VP8L", dict(subs)[b"VP8L"]))), firstFrame=[0, 0, CW, CH])

# Hand assembled: an odd placed frame (6, 4), a second frame, then EXIF after the frames.
frame_rgba = rgba_from_rgb(photo_rgb(20, 10, seed=45), alpha_ramp(20, 10))
frame_vp8l = find_chunk(encode(rgba_image(frame_rgba, 20, 10), lossless=True, exact=True), b"VP8L")[1]
second_vp8l = find_chunk(encode(rgb_image(photo_rgb(8, 8, seed=46), 8, 8), lossless=True), b"VP8L")[1]


def anmf(x, y, w, h, flags, *subs):
    return chunk(b"ANMF", le24(x // 2) + le24(y // 2) + le24(w - 1) + le24(h - 1) + le24(80) + bytes([flags]) + b"".join(subs))


crafted_anim = riff(vp8x(CW, CH, 0x02 | 0x10 | 0x08), chunk(b"ANIM", le32(0xFF336699) + le16(0)),
                    anmf(6, 4, 20, 10, 0, chunk(b"VP8L", frame_vp8l)),
                    anmf(0, 0, 8, 8, 2, chunk(b"VP8L", second_vp8l)),
                    chunk(b"EXIF", exif_bytes))
expected = bytearray(CW * CH * 4)
for y in range(10):
    o = ((4 + y) * CW + 6) * 4
    expected[o:o + 80] = frame_rgba[y * 80:(y + 1) * 80]
add_lossless("anim_crafted_offset_exif.webp", crafted_anim, bytes(expected), CW, CH, shape=("Rgb", 8),
             firstFrame=[6, 4, 20, 10], exif={"Make": "Acme"})

# ---------------------------------------------------------------------------------------------
# Lossy: unsupported on this branch, recorded for the lossy decoder's integration

add_lossy("lossy_simple.webp", encode(rgb_image(photo, W, H), quality=80), W, H)

for name, alpha_quality, method in [("lossy_alpha.webp", 100, 4), ("lossy_alpha_quantised.webp", 50, 6)]:
    data = encode(rgba_image(with_alpha, W, H), quality=75, alpha_quality=alpha_quality, method=method)
    offset, payload = find_chunk(data, b"ALPH")
    alpha = pillow_rgba(data)[3::4]
    if alpha_quality == 100:
        assert alpha == photo_alpha, f"{name}: libwebp did not keep the alpha exactly"
    add_lossy(name, data, W, H, alph=describe_alph(data, offset, payload, W, H, alpha))


def alpha_filter(alpha, width, height, method):
    """The forward ALPH filter: residual = alpha - prediction, predictions as the decoder makes them."""
    out = bytearray(len(alpha))
    for y in range(height):
        for x in range(width):
            a = alpha[y * width + x]
            if method == 0:
                pred = 0
            elif y == 0:
                pred = 0 if x == 0 else alpha[x - 1]
            elif method == 1:
                pred = alpha[(y - 1) * width] if x == 0 else alpha[y * width + x - 1]
            elif method == 2:
                pred = alpha[(y - 1) * width + x]
            elif x == 0:
                pred = alpha[(y - 1) * width]
            else:
                pred = clamp(alpha[y * width + x - 1] + alpha[(y - 1) * width + x] - alpha[(y - 1) * width + x - 1])
            out[y * width + x] = (a - pred) & 0xFF
    return bytes(out)


# Every filter with both compressions, on one lossy bitstream, so the alpha decoder is checked
# against libwebp for each combination libwebp's own encoder might never choose here.
lossy_vp8 = find_chunk(encode(rgb_image(photo, W, H), quality=80), b"VP8 ")[1]
crafted_alpha = bytes((a * 3 + (x * 11) % 17) & 0xFF if 8 <= y < 40 else photo_alpha[y * W + x]
                      for y in range(H) for x in range(W) for a in [photo_alpha[y * W + x]])
for method in range(4):
    filtered = alpha_filter(crafted_alpha, W, H, method)
    green = Image.merge("RGB", (Image.new("L", (W, H), 0), Image.frombytes("L", (W, H), filtered), Image.new("L", (W, H), 0)))
    compressed = find_chunk(encode(green, lossless=True, exact=True), b"VP8L")[1][5:]
    for compression, stream in [(0, filtered), (1, compressed)]:
        header = bytes([(method << 2) | compression])
        data = riff(vp8x(W, H, 0x10), chunk(b"ALPH", header + stream), chunk(b"VP8 ", lossy_vp8))
        offset, payload = find_chunk(data, b"ALPH")
        assert pillow_rgba(data)[3::4] == crafted_alpha, f"libwebp decodes filter {method} compression {compression} differently"
        add_lossy(f"alph_filter{method}_{'lossless' if compression else 'raw'}.webp", data, W, H,
                  alph=describe_alph(data, offset, payload, W, H, crafted_alpha))

anim_lossy = encode(rgba_image(frame1, CW, CH), save_all=True, append_images=[rgba_image(frame2, CW, CH)],
                    lossless=False, quality=70, duration=[100, 100])
assert any(t == b"VP8 " for t, _ in anmf_frames(anim_lossy)[0][4])
# As for anim_lossless_offset, libwebp stores only opaque frames, leaves the VP8X alpha flag
# clear, and Pillow then reports the whole canvas opaque. The canvas around the first frame is
# transparent, as libwebp's animation decoder returns it, so the expected alpha is the frame's own.
add_lossy("anim_lossy.webp", anim_lossy, CW, CH, alpha=frame1[3::4])

# ---------------------------------------------------------------------------------------------
# Corrupt files

good = encode(rgb_image(photo, W, H), lossless=True, exact=True)
good_vp8l = find_chunk(good, b"VP8L")[1]
add("truncated_bitstream.webp", riff(chunk(b"VP8L", good_vp8l[:len(good_vp8l) // 2])), outcome="corrupt")
add("truncated_file.webp", good[:len(good) // 2], outcome="corrupt")
add("riff_size_too_small.webp", good[:4] + le32(8) + good[8:], outcome="corrupt")
add("bad_signature.webp", good[:20] + b"\x2e" + good[21:], outcome="corrupt")
add("bad_version.webp", good[:24] + bytes([good[24] | 0x20]) + good[25:], outcome="corrupt")
add("no_image_chunk.webp", riff(vp8x(W, H, 0), chunk(b"EXIF", exif_bytes)), outcome="corrupt")
add("unknown_first_chunk.webp", riff(chunk(b"JUNK", b"1234"), chunk(b"VP8L", find_chunk(good, b"VP8L")[1])), outcome="corrupt")
add("canvas_mismatch.webp", riff(vp8x(W + 2, H, 0), chunk(b"VP8L", find_chunk(good, b"VP8L")[1])), outcome="corrupt")
add("frame_outside_canvas.webp", riff(vp8x(CW, CH, 0x02), chunk(b"ANIM", le32(0) + le16(0)),
                                      anmf(30, 4, 20, 10, 0, chunk(b"VP8L", frame_vp8l))), outcome="corrupt")
add("frame_without_anim.webp", riff(vp8x(CW, CH, 0x02), anmf(6, 4, 20, 10, 0, chunk(b"VP8L", frame_vp8l))), outcome="corrupt")
add("frame_size_mismatch.webp", riff(vp8x(CW, CH, 0x02), chunk(b"ANIM", le32(0) + le16(0)),
                                     anmf(0, 0, 22, 10, 0, chunk(b"VP8L", frame_vp8l))), outcome="corrupt")
for kind in ["cache_bits_12", "incomplete_code", "repeated_transform", "copy_before_start", "code_length_overrun", "truncated"]:
    add(f"crafted_{kind}.webp", corrupt_stream(kind), outcome="corrupt")

write_manifest(FOLDER, entries)
total = sum(os.path.getsize(os.path.join(os.path.dirname(os.path.abspath(__file__)), FOLDER, e["file"])) for e in entries)
print(len(entries), "WebP fixtures,", total, "bytes of fixture files")
