"""JPEG sample decoding fixtures. The decoder ports libjpeg's integer IDCT, fancy upsampling and
colour conversion, so its output is compared exactly with libjpeg-turbo's, through Pillow's
decoder (default options: the accurate integer IDCT and fancy upsampling).

Pillow writes the ordinary files: baseline and progressive at 4:4:4, 4:2:2 and 4:2:0, grey, CMYK,
restart intervals, optimised Huffman tables and extreme qualities. Files Pillow cannot write come
from the small baseline writer below: 4:4:0 and 4:1:1 sampling, one scan per component, YCCK and
CMYK without an Adobe marker, and RGB marked by an Adobe transform or by component IDs.

Reduced decoding is compared with Pillow's draft() at 1/2, 1/4 and 1/8, which uses libjpeg's
scaled IDCTs.

CMYK: TFM.Imaging holds 0 as no ink. A file with an Adobe marker stores its samples inverted, and
Pillow inverts them back, so its output is the expected samples. Pillow also inverts a file
without the marker, which TFM.Imaging, following the marker, does not; for those the expected
samples are Pillow's inverted back.

Each manifest entry: file, outcome, width, height, colour, sha256 of the expected samples and the
gzip file holding them (so a test can report how far off a mismatch is), and "reduced", the same
for each draft scale."""
import gzip
import io
import math
import struct
import PIL
from PIL import Image, features
from common import photo_rgb, sha256, write_bytes, write_manifest

FOLDER = "jpeg-decode"
DECODED_BY = f"Pillow {PIL.__version__}, libjpeg-turbo {features.version('libjpeg_turbo')}, default options"
entries = []

ZIGZAG = [0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21,
          28, 35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54,
          47, 55, 62, 63]


# ---- reference decode -------------------------------------------------------------------------

def reference(data, scale=1):
    """Pillow's decode, as the samples TFM.Imaging must produce, with the colour model name."""
    im = Image.open(io.BytesIO(data))
    if scale > 1:
        im.draft(im.mode, (im.width // scale, im.height // scale))
    im.load()
    if im.mode == "L":
        return im.width, im.height, "Grey", im.tobytes()
    if im.mode == "CMYK":
        samples = im.tobytes()
        if b"Adobe" not in data:
            samples = bytes(255 - b for b in samples)
        return im.width, im.height, "Cmyk", samples
    assert im.mode == "RGB", im.mode
    return im.width, im.height, "Rgb", im.tobytes()


def add(name, data, reduce=(), outcome="decoded"):
    write_bytes(FOLDER, name, data)
    entry = {"file": name, "outcome": outcome}
    if outcome == "decoded":
        w, h, colour, samples = reference(data)
        expected = f"expected/{name}.raw.gz"
        write_bytes(FOLDER, expected, gzip.compress(samples, mtime=0))
        entry.update({"width": w, "height": h, "colour": colour, "sha256": sha256(samples), "expected": expected,
                      "decodedBy": DECODED_BY})
        reduced = []
        for scale in reduce:
            rw, rh, rcolour, rsamples = reference(data, scale)
            assert rcolour == colour and (rw, rh) == (-(-w // scale), -(-h // scale)), (name, scale, rw, rh)
            rexpected = f"expected/{name}.{scale}.raw.gz"
            write_bytes(FOLDER, rexpected, gzip.compress(rsamples, mtime=0))
            reduced.append({"scale": scale, "width": rw, "height": rh, "sha256": sha256(rsamples), "expected": rexpected})
        if reduced:
            entry["reduced"] = reduced
    entries.append(entry)


def pillow(image, **kw):
    buf = io.BytesIO()
    image.save(buf, "JPEG", **kw)
    return buf.getvalue()


def source(w, h, seed=1):
    return Image.frombytes("RGB", (w, h), photo_rgb(w, h, seed))


# ---- a small baseline writer, for what Pillow cannot write ------------------------------------

def huffman_tables_from(data):
    """The standard (Annex K) tables, taken from the DHT segments of a Pillow file written without
    optimisation, rather than typed in."""
    tables = {}
    pos = 2
    while pos < len(data):
        marker = data[pos + 1]
        length = struct.unpack(">H", data[pos + 2:pos + 4])[0]
        if marker == 0xC4:
            seg = data[pos + 4:pos + 2 + length]
            i = 0
            while i < len(seg):
                tc_th = seg[i]
                bits = list(seg[i + 1:i + 17])
                vals = list(seg[i + 17:i + 17 + sum(bits)])
                tables[tc_th] = (bits, vals)
                i += 17 + sum(bits)
        if marker == 0xDA:
            break
        pos += 2 + length
    return tables


STD = huffman_tables_from(pillow(source(16, 16), quality=75))
assert set(STD) == {0x00, 0x01, 0x10, 0x11}, STD.keys()


def codes(bits, vals):
    table = {}
    code = 0
    k = 0
    for length in range(1, 17):
        for _ in range(bits[length - 1]):
            table[vals[k]] = (code, length)
            code += 1
            k += 1
        code <<= 1
    return table


class Bits:
    def __init__(self):
        self.out = bytearray()
        self.acc = 0
        self.n = 0

    def put(self, value, length):
        for i in range(length - 1, -1, -1):
            self.acc = (self.acc << 1) | ((value >> i) & 1)
            self.n += 1
            if self.n == 8:
                self.out.append(self.acc)
                if self.acc == 0xFF:
                    self.out.append(0)
                self.acc = self.n = 0

    def flush(self):
        while self.n:
            self.put(1, 1)


def category(v):
    return 0 if v == 0 else abs(v).bit_length()


def magnitude_bits(v, size):
    return v if v >= 0 else v + (1 << size) - 1


def fdct(block):
    out = [0.0] * 64
    for v in range(8):
        for u in range(8):
            s = 0.0
            for y in range(8):
                for x in range(8):
                    s += block[y * 8 + x] * math.cos((2 * x + 1) * u * math.pi / 16) * math.cos((2 * y + 1) * v * math.pi / 16)
            cu = 1 / math.sqrt(2) if u == 0 else 1
            cv = 1 / math.sqrt(2) if v == 0 else 1
            out[v * 8 + u] = s * cu * cv / 4
    return out


QUANT = [[max(1, 3 + (i % 8) + (i // 8)) for i in range(64)], [max(1, 5 + 2 * ((i % 8) + (i // 8))) for i in range(64)]]


def downsample(plane, w, h, fx, fy):
    cw, ch = -(-w // fx), -(-h // fy)
    out = []
    for y in range(ch):
        for x in range(cw):
            total = n = 0
            for dy in range(fy):
                for dx in range(fx):
                    sx, sy = min(w - 1, x * fx + dx), min(h - 1, y * fy + dy)
                    total += plane[sy * w + sx]
                    n += 1
            out.append((total + n // 2) // n)
    return out, cw, ch


def write_jpeg(planes, w, h, factors, ids=None, adobe=None, jfif=True, interleaved=True, restart=0):
    """planes: full size sample planes, one per component, already in the stored colour space.
    factors: (h, v) per component. adobe: None, or the APP14 transform to write."""
    n = len(planes)
    ids = ids or list(range(1, n + 1))
    hmax = max(f[0] for f in factors)
    vmax = max(f[1] for f in factors)
    tq = [0 if c == 0 or (n == 4 and c == 3) else 1 for c in range(n)]
    comp = []
    for c in range(n):
        fx, fy = hmax // factors[c][0], vmax // factors[c][1]
        samples, cw, ch = downsample(planes[c], w, h, fx, fy)
        comp.append((samples, cw, ch))

    out = bytearray(b"\xff\xd8")
    if jfif:
        out += b"\xff\xe0" + struct.pack(">H", 16) + b"JFIF\x00\x01\x01\x00\x00\x01\x00\x01\x00\x00"
    if adobe is not None:
        out += b"\xff\xee" + struct.pack(">H", 14) + b"Adobe" + struct.pack(">HHHB", 100, 0, 0, adobe)
    for t in range(2):
        out += b"\xff\xdb" + struct.pack(">H", 67) + bytes([t]) + bytes(QUANT[t][ZIGZAG[i]] for i in range(64))
    out += b"\xff\xc0" + struct.pack(">HBHHB", 8 + 3 * n, 8, h, w, n)
    for c in range(n):
        out += bytes([ids[c], factors[c][0] << 4 | factors[c][1], tq[c]])
    for key, (bits, vals) in sorted(STD.items()):
        out += b"\xff\xc4" + struct.pack(">H", 19 + len(vals)) + bytes([key]) + bytes(bits) + bytes(vals)
    if restart:
        out += b"\xff\xdd" + struct.pack(">HH", 4, restart)

    dc_codes = [codes(*STD[0x00]), codes(*STD[0x01])]
    ac_codes = [codes(*STD[0x10]), codes(*STD[0x11])]

    def block_at(c, bx, by):
        samples, cw, ch = comp[c]
        values = [samples[min(ch - 1, by * 8 + y) * cw + min(cw - 1, bx * 8 + x)] - 128 for y in range(8) for x in range(8)]
        coef = fdct(values)
        q = QUANT[tq[c]]
        return [int(round(coef[ZIGZAG[i]] / q[ZIGZAG[i]])) for i in range(64)]

    def encode_block(bits, c, block, pred):
        table = 0 if tq[c] == 0 else 1
        diff = block[0] - pred[c]
        pred[c] = block[0]
        size = category(diff)
        bits.put(*dc_codes[table][size])
        if size:
            bits.put(magnitude_bits(diff, size), size)
        run = 0
        for k in range(1, 64):
            v = block[k]
            if v == 0:
                run += 1
                continue
            while run > 15:
                bits.put(*ac_codes[table][0xF0])
                run -= 16
            size = category(v)
            bits.put(*ac_codes[table][(run << 4) | size])
            bits.put(magnitude_bits(v, size), size)
            run = 0
        if run:
            bits.put(*ac_codes[table][0x00])

    def scan(components, units):
        """units: a list of MCUs, each a list of (component, bx, by)."""
        nonlocal out
        out += b"\xff\xda" + struct.pack(">HB", 6 + 2 * len(components), len(components))
        for c in components:
            table = 0 if tq[c] == 0 else 1
            out += bytes([ids[c], table << 4 | table])
        out += b"\x00\x3f\x00"
        bits = Bits()
        pred = [0] * n
        for i, mcu in enumerate(units):
            if restart and i and i % restart == 0:
                bits.flush()
                out += bits.out + bytes([0xFF, 0xD0 + ((i // restart - 1) & 7)])
                bits = Bits()
                pred = [0] * n
            for (c, bx, by) in mcu:
                encode_block(bits, c, block_at(c, bx, by), pred)
        bits.flush()
        out += bits.out

    if interleaved and n > 1:
        mx, my = -(-w // (8 * hmax)), -(-h // (8 * vmax))
        units = [[(c, x * factors[c][0] + bx, y * factors[c][1] + by)
                  for c in range(n) for by in range(factors[c][1]) for bx in range(factors[c][0])]
                 for y in range(my) for x in range(mx)]
        scan(list(range(n)), units)
    else:
        for c in range(n):
            _, cw, ch = comp[c]
            scan([c], [[(c, x, y)] for y in range(-(-ch // 8)) for x in range(-(-cw // 8))])
    out += b"\xff\xd9"
    return bytes(out)


def ycc_planes(image):
    ycc = image.convert("YCbCr")
    return [list(ycc.getchannel(i).tobytes()) for i in range(3)]


def rgb_planes(image):
    return [list(image.getchannel(i).tobytes()) for i in range(3)]


# ---- fixtures ---------------------------------------------------------------------------------

SUBSAMPLING = {"444": 0, "422": 1, "420": 2}
for w, h in ((1, 1), (7, 9), (17, 33), (64, 48)):
    img = source(w, h, seed=w + h)
    for name, sub in SUBSAMPLING.items():
        reduce = (2, 4, 8) if (w, h) in ((17, 33), (64, 48)) else ()
        add(f"baseline_{name}_{w}x{h}.jpg", pillow(img, quality=80, subsampling=sub), reduce)
        add(f"progressive_{name}_{w}x{h}.jpg", pillow(img, quality=80, subsampling=sub, progressive=True), reduce)
    reduce = (2, 4, 8) if (w, h) == (64, 48) else ()
    add(f"grey_{w}x{h}.jpg", pillow(img.convert("L"), quality=80), reduce)
    add(f"grey_progressive_{w}x{h}.jpg", pillow(img.convert("L"), quality=80, progressive=True), reduce)

img = source(64, 48, seed=9)
add("quality_100_444.jpg", pillow(img, quality=100, subsampling=0))
add("quality_5_420.jpg", pillow(img, quality=5, subsampling=2))
add("optimised_420.jpg", pillow(img, quality=80, subsampling=2, optimize=True))
add("restart_every_mcu_420.jpg", pillow(img, quality=80, subsampling=2, restart_marker_blocks=1))
add("restart_every_row_422.jpg", pillow(img, quality=80, subsampling=1, restart_marker_rows=1))
add("restart_progressive_420.jpg", pillow(img, quality=80, subsampling=2, progressive=True, restart_marker_blocks=3))
add("cmyk_adobe.jpg", pillow(img.convert("CMYK"), quality=85), (2, 4, 8))
add("cmyk_adobe_progressive.jpg", pillow(img.convert("CMYK"), quality=85, progressive=True))
add("edge_colours_444.jpg", pillow(Image.frombytes("RGB", (16, 8), bytes([255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 255, 255,
                                                                            255, 255, 0, 0, 255, 255, 255, 0, 255] * 16)), quality=95, subsampling=0))

def close_to(data, planes, what):
    """Guards the writer above: Pillow's decode of its file must be near the source it was given. A
    wrong table or block order gives a mean error of 60 or more; chroma subsampling of the busy
    test pattern alone gives up to about 20."""
    _, _, _, samples = reference(data)
    n = len(planes)
    flat = [planes[c][p] for p in range(len(planes[0])) for c in range(n)]
    mean = sum(abs(a - b) for a, b in zip(samples, flat)) / len(flat)
    assert mean < 24, (what, mean)
    return data


rgb_source = rgb_planes(img)
cmyk_source = [list(img.convert("CMYK").getchannel(i).tobytes()) for i in range(4)]
ycc = ycc_planes(img)
odd = source(23, 13, 4)

add("sampling_440.jpg", close_to(write_jpeg(ycc, 64, 48, [(1, 2), (1, 1), (1, 1)]), rgb_source, "440"), (2, 4, 8))
add("sampling_411.jpg", close_to(write_jpeg(ycc, 64, 48, [(4, 1), (1, 1), (1, 1)]), rgb_source, "411"), (2, 4, 8))
add("sampling_420_odd_size.jpg", close_to(write_jpeg(ycc_planes(odd), 23, 13, [(2, 2), (1, 1), (1, 1)]), rgb_planes(odd), "odd"))
add("non_interleaved_420.jpg", close_to(write_jpeg(ycc, 64, 48, [(2, 2), (1, 1), (1, 1)], interleaved=False), rgb_source, "nonint"))
add("rgb_adobe_transform_0.jpg", close_to(write_jpeg(rgb_source, 64, 48, [(1, 1)] * 3, adobe=0, jfif=False), rgb_source, "adobe0"))
add("rgb_component_ids.jpg", close_to(write_jpeg(rgb_source, 64, 48, [(1, 1)] * 3, ids=[82, 71, 66], jfif=False), rgb_source, "ids"))
add("own_restart_420.jpg", close_to(write_jpeg(ycc, 64, 48, [(2, 2), (1, 1), (1, 1)], restart=2), rgb_source, "restart"))

# YCCK: a decoder turns YCC into R, G and B and takes C = 255 - R, M = 255 - G, Y = 255 - B, which
# is Adobe's inverted CMYK; K is stored inverted as it is. So the colour channels are coded as the
# plain C, M and Y, and K inverted.
inverted_k = [255 - v for v in cmyk_source[3]]
as_rgb = Image.merge("RGB", [Image.frombytes("L", (64, 48), bytes(cmyk_source[i])) for i in range(3)])
add("ycck_adobe.jpg", close_to(write_jpeg(ycc_planes(as_rgb) + [inverted_k], 64, 48, [(2, 2), (1, 1), (1, 1), (2, 2)],
                                          adobe=2, jfif=False), cmyk_source, "ycck"), (2, 4, 8))
add("cmyk_no_adobe.jpg", close_to(write_jpeg(cmyk_source, 64, 48, [(1, 1)] * 4, jfif=False), cmyk_source, "cmyk"))

# Damaged files. Each is cut or altered from a good one.
good = pillow(img, quality=80, subsampling=2)
sos = good.index(b"\xff\xda")
scan_start = sos + 2 + struct.unpack(">H", good[sos + 2:sos + 4])[0]
add("truncated_scan.jpg", good[:scan_start + (len(good) - scan_start) // 2], outcome="corrupt")
add("truncated_progressive.jpg", (lambda d: d[:len(d) * 2 // 3])(pillow(img, quality=80, progressive=True)), outcome="corrupt")
add("bad_huffman_code.jpg", good[:scan_start + 4] + b"\xff\x00" * 40 + good[scan_start + 84:], outcome="corrupt")
dht = good.index(b"\xff\xc4")
no_dht = good
while b"\xff\xc4" in no_dht:
    i = no_dht.index(b"\xff\xc4")
    no_dht = no_dht[:i] + no_dht[i + 2 + struct.unpack(">H", no_dht[i + 2:i + 4])[0]:]
add("no_huffman_tables.jpg", no_dht, outcome="corrupt")
no_dqt = good
while b"\xff\xdb" in no_dqt:
    i = no_dqt.index(b"\xff\xdb")
    no_dqt = no_dqt[:i] + no_dqt[i + 2 + struct.unpack(">H", no_dqt[i + 2:i + 4])[0]:]
add("no_quant_tables.jpg", no_dqt, outcome="corrupt")
rst = pillow(img, quality=80, subsampling=2, restart_marker_blocks=1)
i = rst.index(b"\xff\xd1")
add("wrong_restart_marker.jpg", rst[:i] + b"\xff\xd5" + rst[i + 2:], outcome="corrupt")
# Scan data that stops at a marker: libjpeg fills the rest with zeros and Pillow decodes it.
add("scan_cut_at_eoi.jpg", good[:scan_start + (len(good) - scan_start) // 2] + b"\xff\xd9")

write_manifest(FOLDER, entries)
print(len(entries), "JPEG decoding fixtures,", DECODED_BY)
