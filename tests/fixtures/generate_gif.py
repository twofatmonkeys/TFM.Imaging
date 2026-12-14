"""GIF fixtures. Most are written by the small GIF and LZW encoder below rather than by Pillow, so
the damaged and unusual cases (deferred clear, bad codes, indices past the table, frames off the
screen) can be made exactly. The expected pixels are worked out here from the source indices and
the colour table, following the rules the decoder documents, and never from another decoder.
Pillow only writes two ordinary files and double checks that the encoder below is sound.

Each manifest entry records the outcome ("decoded" or "corrupt") and, for a decoded file, the
size, bits per component, palette size, colour key or alpha plane, and the SHA-256 of the image
as canonical RGBA (see Canonical.ToRgba in the tests)."""
import io
from PIL import Image
from common import lcg, photo_rgb, sha256, write_bytes, write_manifest

FOLDER = "gif"
CLEAR_ON_FULL, DEFER_ON_FULL = "clear", "defer"


# ---- LZW --------------------------------------------------------------------------------------

class BitWriter:
    """Packs codes least significant bit first, as GIF does."""

    def __init__(self):
        self.out = bytearray()
        self.acc = 0
        self.count = 0
        self.position = 0

    def write(self, code, size):
        self.acc |= code << self.count
        self.count += size
        self.position += size
        while self.count >= 8:
            self.out.append(self.acc & 0xFF)
            self.acc >>= 8
            self.count -= 8

    def finish(self):
        if self.count:
            self.out.append(self.acc & 0xFF)
        return bytes(self.out)


def lzw_encode(pixels, min_code, on_full=CLEAR_ON_FULL, clear_first=True, end=True, bad_code_after=None):
    """GIF LZW. Returns (data, marks), where marks[i] is (bit position after code i, pixels the
    codes so far stand for), which tells a fixture how many pixels survive a cut.

    on_full: CLEAR_ON_FULL sends a clear code when the table reaches 4096 entries, as most
    encoders do; DEFER_ON_FULL keeps going with 12-bit codes and no new entries (legal, rare).
    bad_code_after: encode only that many pixels, then a code past the table, then some noise."""
    clear = 1 << min_code
    out = BitWriter()
    marks = []
    st = {}

    def reset():
        st.update(table={}, next=clear + 2, size=min_code + 1)

    def emit(code, done):
        out.write(code, st["size"])
        marks.append((out.position, done))

    reset()
    if clear_first:
        emit(clear, 0)
    count = len(pixels) if bad_code_after is None else bad_code_after
    current = None
    for i in range(count):
        px = pixels[i]
        if current is None:
            current = px
            continue
        known = st["table"].get((current, px))
        if known is not None:
            current = known
            continue
        emit(current, i)
        if st["next"] < 4096:
            st["table"][(current, px)] = st["next"]
            st["next"] += 1
            # The decoder adds each entry one code later than the encoder, so the code size
            # grows once the encoder's next free code passes 2^size, not when it reaches it.
            if st["next"] > (1 << st["size"]) and st["size"] < 12:
                st["size"] += 1
        if st["next"] == 4096 and on_full == CLEAR_ON_FULL:
            emit(clear, i)
            reset()
        current = px
    if current is not None:
        emit(current, count)
    if bad_code_after is not None:
        bad = (1 << st["size"]) - 1
        # The decoder's next free code lags the encoder's by one; the bad code must be past it.
        assert bad >= st["next"], "choose a smaller cut so the bad code is out of the table"
        emit(bad, count)
        for code in (1, 2, 3):
            emit(code, count)
    if end:
        emit(clear + 1, count)
    return out.finish(), marks


# ---- GIF container ----------------------------------------------------------------------------

def u16(v):
    return v.to_bytes(2, "little")


def table_field(colours):
    """The size field, bytes and entries of a colour table: 2^(field+1) entries, padded with black."""
    field, size = 0, 2
    while size < len(colours):
        field += 1
        size *= 2
    data = b"".join(bytes(c) for c in colours) + b"\0" * (3 * (size - len(colours)))
    return field, data, [tuple(c) for c in colours] + [(0, 0, 0)] * (size - len(colours))


def sub_blocks(data, terminator=True):
    out = bytearray()
    for i in range(0, len(data), 255):
        part = data[i:i + 255]
        out.append(len(part))
        out += part
    if terminator:
        out.append(0)
    return bytes(out)


def header(width, height, gct=None, version=b"GIF89a"):
    flags, table = 0x70, b""
    if gct is not None:
        field, table, _ = table_field(gct)
        flags |= 0x80 | field
    return version + u16(width) + u16(height) + bytes([flags, 0, 0]) + table


def gce(transparent=None, delay=0, disposal=0):
    flags = (disposal << 2) | (1 if transparent is not None else 0)
    return b"\x21\xf9\x04" + bytes([flags]) + u16(delay) + bytes([transparent or 0]) + b"\x00"


def comment(text):
    return b"\x21\xfe" + sub_blocks(text)


def application(identifier, payload):
    assert len(identifier) == 11
    return b"\x21\xff\x0b" + identifier + sub_blocks(payload)


def plain_text(text):
    grid = u16(0) + u16(0) + u16(64) + u16(16) + bytes([8, 16, 1, 0])
    return b"\x21\x01\x0c" + grid + sub_blocks(text)


def interlace_order(height):
    return [y for start, step in ((0, 8), (4, 8), (2, 4), (1, 2)) for y in range(start, height, step)]


class Frame:
    """One image: its geometry, indices in display order, and how its data was coded."""

    def __init__(self, width, height, indices, min_code, left=0, top=0, lct=None, interlace=False, **lzw):
        self.width, self.height, self.left, self.top = width, height, left, top
        self.indices, self.min_code, self.lct, self.interlace = indices, min_code, lct, interlace
        self.rows = interlace_order(height) if interlace else list(range(height))
        stream = [indices[y * width + x] for y in self.rows for x in range(width)]
        self.data, self.marks = lzw_encode(stream, min_code, **lzw)
        self.decoded = len(stream) if lzw.get("bad_code_after") is None else lzw["bad_code_after"]

    def prefix_length(self):
        """Bytes of the image block before its first sub-block."""
        return len(self.block()) - len(sub_blocks(self.data))

    def block(self, data=None, terminator=True):
        flags, table = (0x40 if self.interlace else 0), b""
        if self.lct is not None:
            field, table, _ = table_field(self.lct)
            flags |= 0x80 | field
        descriptor = b"\x2c" + u16(self.left) + u16(self.top) + u16(self.width) + u16(self.height) + bytes([flags])
        return descriptor + table + bytes([self.min_code]) + sub_blocks(self.data if data is None else data, terminator)

    def cut(self, data_bytes):
        """The image data cut after data_bytes bytes; records how many stream pixels still decode.
        The bits left after the last whole code are the start of the next code, too few to read."""
        whole = [done for bit, done in self.marks if bit <= 8 * data_bytes]
        self.decoded = whole[-1] if whole else 0
        return self.data[:data_bytes]

    def display(self):
        """Indices in display order, None for pixels the data never reached."""
        out = [None] * (self.width * self.height)
        done = 0
        for y in self.rows:
            for x in range(self.width):
                if done < self.decoded:
                    out[y * self.width + x] = self.indices[y * self.width + x]
                done += 1
        return out


# ---- What the decoder must produce --------------------------------------------------------------

def depth_for(count):
    return 1 if count <= 2 else 2 if count <= 4 else 4 if count <= 16 else 8


def expected(screen, frame, table, transparent=None):
    """The decoder's documented rules, worked independently: canvas, palette size and depth,
    colour key or alpha, and the canonical RGBA hash."""
    if table is None:
        size = 1 << frame.min_code
        table = [(i * 255 // (size - 1),) * 3 for i in range(size)]
    else:
        table = table_field(table)[2]
    sw, sh = screen
    cw, ch, left, top = (frame.width, frame.height, 0, 0) if sw == 0 or sh == 0 else (sw, sh, frame.left, frame.top)
    fill = transparent if transparent is not None else 0
    display = [fill if v is None else v for v in frame.display()]
    vis_w = 0 if left >= cw else min(frame.width, cw - left)
    vis_h = 0 if top >= ch else min(frame.height, ch - top)
    outside = not (left == 0 and top == 0 and vis_w == cw and vis_h == ch)

    frame_max = len(table) - 1
    for y in range(vis_h):
        for x in range(vis_w):
            frame_max = max(frame_max, display[y * frame.width + x])
    count, outside_value, alpha = frame_max + 1, 0, False
    if outside:
        if transparent is not None:
            outside_value, count = transparent, max(count, transparent + 1)
        elif count < 256:
            outside_value, count = count, count + 1
        else:
            alpha = True
    palette = table + [(0, 0, 0)] * (count - len(table))
    key = None
    if transparent is not None:
        key = [transparent, transparent] if transparent < count else None
    elif outside and not alpha:
        key = [outside_value, outside_value]

    rgba = bytearray()
    for cy in range(ch):
        for cx in range(cw):
            fx, fy = cx - left, cy - top
            if 0 <= fx < vis_w and 0 <= fy < vis_h:
                v = display[fy * frame.width + fx]
                a = 0 if transparent is not None and v == transparent else 255
            else:
                v, a = outside_value, 0
            rgba += bytes(palette[v]) + bytes([a])
    return dict(outcome="decoded", width=cw, height=ch, bitsPerComponent=depth_for(count), paletteSize=count,
                colourKey=key, hasAlpha=alpha, rgbaSha256=sha256(bytes(rgba)))


# ---- Source pictures ----------------------------------------------------------------------------

def palette_of(n, seed):
    noise = lcg(seed)
    return [(next(noise), next(noise), next(noise)) for _ in range(n)]


def pattern(width, height, colours, seed=0):
    """Indices with flat areas, stripes and some noise, so LZW strings vary in length."""
    noise = lcg(seed + 7)
    out = []
    for y in range(height):
        for x in range(width):
            n = next(noise)
            if (x // 5 + y // 3) % 3 == 0:
                v = (x + y) // 4
            elif n < 40:
                v = n
            else:
                v = (x * 3 + y) // 7
            out.append(v % colours)
    return out


def noise_indices(count, colours, seed):
    noise = lcg(seed)
    return [next(noise) % colours for _ in range(count)]


entries = []


def add(name, data, expect, pillow_check=False):
    write_bytes(FOLDER, name, data)
    entries.append({"file": name, **expect})
    if pillow_check:
        check_with_pillow(name, data, expect)


def opaque_rgba(im):
    rgb = im.convert("RGB").tobytes()
    return b"".join(rgb[i:i + 3] + b"\xff" for i in range(0, len(rgb), 3))


def check_with_pillow(name, data, expect):
    """Proves the encoder above against an independent decoder, for well formed opaque files.
    The expected values themselves never come from here."""
    im = Image.open(io.BytesIO(data))
    im.seek(0)
    rgba = opaque_rgba(im)
    assert sha256(rgba) == expect["rgbaSha256"], f"Pillow decodes {name} differently"


def corrupt(name, data):
    write_bytes(FOLDER, name, data)
    entries.append({"file": name, "outcome": "corrupt"})


def simple(name, width, height, colours, min_code, seed, version=b"GIF89a", interlace=False, **lzw):
    table = palette_of(colours, seed)
    f = Frame(width, height, pattern(width, height, colours, seed), min_code, interlace=interlace, **lzw)
    data = header(width, height, table, version) + f.block() + b"\x3b"
    add(name, data, expected((width, height), f, table), pillow_check=True)


# ---- Fixtures -----------------------------------------------------------------------------------

# One per packing depth, with widths that leave a partial last byte.
simple("colours_2.gif", 41, 30, 2, 2, 1)
simple("colours_4.gif", 33, 21, 4, 2, 2)
simple("colours_8.gif", 30, 20, 8, 3, 3)
simple("colours_16.gif", 37, 19, 16, 4, 4)
simple("colours_256.gif", 48, 40, 256, 8, 5)
simple("gif87a.gif", 24, 16, 16, 4, 6, version=b"GIF87a")
simple("interlaced.gif", 30, 37, 16, 4, 7, interlace=True)
simple("interlaced_short.gif", 7, 3, 4, 2, 8, interlace=True)
simple("no_leading_clear.gif", 20, 12, 4, 2, 9, clear_first=False)

# Noise in 256 colours fills the 4096 entry table several times: 12-bit codes and clears.
W = H = 96
noise = noise_indices(W * H, 256, 10)
table = palette_of(256, 10)
f = Frame(W, H, noise, 8)
add("max_code_size.gif", header(W, H, table) + f.block() + b"\x3b", expected((W, H), f, table), pillow_check=True)
f = Frame(W, H, noise, 8, on_full=DEFER_ON_FULL)
add("deferred_clear.gif", header(W, H, table) + f.block() + b"\x3b", expected((W, H), f, table))

# Local table over a global one; local table only; no table at all (grey ramp).
gct, lct = palette_of(4, 11), palette_of(16, 12)
f = Frame(26, 18, pattern(26, 18, 16, 11), 4, lct=lct)
add("local_table.gif", header(26, 18, gct) + f.block() + b"\x3b", expected((26, 18), f, lct), pillow_check=True)
lct = palette_of(2, 13)
f = Frame(19, 9, pattern(19, 9, 2, 13), 2, lct=lct)
add("local_table_only.gif", header(19, 9) + f.block() + b"\x3b", expected((19, 9), f, lct))
f = Frame(22, 14, pattern(22, 14, 16, 14), 4)
add("no_table.gif", header(22, 14) + f.block() + b"\x3b", expected((22, 14), f, None))

# Transparency.
table = palette_of(4, 15)
f = Frame(25, 15, pattern(25, 15, 4, 15), 2)
add("transparent_index.gif", header(25, 15, table) + gce(2) + f.block() + b"\x3b", expected((25, 15), f, table, 2))
f = Frame(25, 15, pattern(25, 15, 4, 16), 2)
add("transparent_index_unused.gif", header(25, 15, table) + gce(200) + f.block() + b"\x3b",
    expected((25, 15), f, table, 200))

# Frames that do not cover the screen.
table = palette_of(4, 17)
f = Frame(20, 12, pattern(20, 12, 4, 17), 2, left=7, top=5)
add("offset_frame_transparent.gif", header(40, 30, table) + gce(1) + f.block() + b"\x3b",
    expected((40, 30), f, table, 1))
add("offset_frame_opaque.gif", header(40, 30, table) + f.block() + b"\x3b", expected((40, 30), f, table))
table = palette_of(256, 18)
f = Frame(20, 12, pattern(20, 12, 256, 18), 8, left=3, top=9)
add("offset_frame_full_palette.gif", header(32, 24, table) + f.block() + b"\x3b", expected((32, 24), f, table))
table = palette_of(4, 19)
f = Frame(20, 20, pattern(20, 20, 4, 19), 2, left=5, top=5, interlace=True)
add("frame_beyond_screen.gif", header(16, 16, table) + f.block() + b"\x3b", expected((16, 16), f, table))
f = Frame(6, 6, pattern(6, 6, 4, 20), 2, left=50, top=50)
add("frame_off_screen.gif", header(16, 16, table) + f.block() + b"\x3b", expected((16, 16), f, table))
f = Frame(10, 8, pattern(10, 8, 4, 21), 2, left=3, top=3)
add("zero_screen.gif", header(0, 0, table) + f.block() + b"\x3b", expected((0, 0), f, table))

# Animation and extensions: only the first frame counts, and its Graphic Control Extension is
# the last one before it, whatever other extensions sit between.
table = palette_of(16, 22)
first = Frame(24, 20, pattern(24, 20, 16, 22), 4)
second = Frame(24, 20, pattern(24, 20, 16, 23), 4, lct=palette_of(16, 23))
third = Frame(10, 10, pattern(10, 10, 16, 24), 4, left=4, top=4)
netscape = application(b"NETSCAPE2.0", b"\x01\x00\x00")
data = (header(24, 20, table) + netscape + gce(5, delay=10) + first.block() + gce(None, delay=10) + second.block()
        + gce(3, delay=10) + third.block() + b"\x3b")
add("animated.gif", data, expected((24, 20), first, table, 5))
f = Frame(24, 20, pattern(24, 20, 16, 25), 4)
data = (header(24, 20, table) + comment(b"A comment that spans " + b"x" * 300 + b" two sub-blocks")
        + gce(None) + application(b"XMP DataXMP", b"<x:xmpmeta/>" * 30) + gce(3) + plain_text(b"Hello")
        + comment(b"last") + f.block() + b"\x3b")
add("extensions.gif", data, expected((24, 20), f, table, 3))

# Indices past the colour table: kept, with the palette padded in black to cover them.
table = palette_of(4, 26)
f = Frame(18, 12, pattern(18, 12, 10, 26), 4)
add("beyond_table.gif", header(18, 12, table) + f.block() + b"\x3b", expected((18, 12), f, table))
table = palette_of(2, 27)
f = Frame(14, 10, pattern(14, 10, 6, 27), 3, left=2, top=1)
add("beyond_table_offset.gif", header(20, 14, table) + f.block() + b"\x3b", expected((20, 14), f, table))
table = palette_of(16, 28)
indices = pattern(16, 10, 16, 28)
indices[37] = 255
f = Frame(16, 10, indices, 8, left=1, top=1)
add("beyond_table_full.gif", header(20, 14, table) + f.block() + b"\x3b", expected((20, 14), f, table))

# Damage after the image data starts: decode what is there, fill the rest.
table = palette_of(4, 29)
f = Frame(30, 20, pattern(30, 20, 4, 29), 2)
data = header(30, 20, table) + f.block(f.cut(len(f.data) // 2), terminator=False)
add("truncated.gif", data, expected((30, 20), f, table))

table = palette_of(256, 30)
f = Frame(48, 37, pattern(48, 37, 256, 30), 8, interlace=True)
block = f.block()
kept = len(f.data) * 2 // 3
assert kept > 255 and kept % 255 != 0
f.cut(kept)
# Cut inside a sub-block: its length byte promises 255 bytes that never come.
cut = f.prefix_length() + kept + kept // 255 + 1
add("truncated_interlaced_transparent.gif", header(48, 37, table) + gce(7) + block[:cut],
    expected((48, 37), f, table, 7))

table = palette_of(16, 31)
f = Frame(24, 16, pattern(24, 16, 16, 31), 8, bad_code_after=150)
add("bad_code.gif", header(24, 16, table) + f.block() + b"\x3b", expected((24, 16), f, table))
f = Frame(24, 16, pattern(24, 16, 16, 32), 4)
add("missing_terminator.gif", header(24, 16, table) + f.block(terminator=False), expected((24, 16), f, table))

# Broken before any image data: corrupt.
whole = header(8, 8, palette_of(4, 33)) + Frame(8, 8, pattern(8, 8, 4, 33), 2).block() + b"\x3b"
corrupt("truncated_screen_descriptor.gif", whole[:10])
corrupt("truncated_global_table.gif", whole[:16])
corrupt("no_image.gif", header(8, 8, palette_of(4, 33)) + comment(b"nothing here") + b"\x3b")
corrupt("unterminated_extension.gif", header(8, 8, palette_of(4, 33)) + b"\x21\xfe\x05abc")
f = Frame(8, 8, pattern(8, 8, 4, 34), 2)
block = bytearray(f.block())
block[10] = 12
corrupt("bad_min_code_size.gif", header(8, 8, palette_of(4, 34)) + bytes(block) + b"\x3b")
f = Frame(0, 0, [], 2)
corrupt("zero_size.gif", header(0, 0, palette_of(4, 35)) + f.block() + b"\x3b")


# Two ordinary files from Pillow. The expected pixels come from the source image; the palette
# size comes from the colour table Pillow chose, read from the file's own header.
def pillow_gif(name, im, **kw):
    buf = io.BytesIO()
    im.save(buf, "GIF", **kw)
    data = buf.getvalue()
    size = 2 << (data[10] & 7)
    pos = 13 + 3 * size
    while data[pos] == 0x21:
        pos += 2
        while data[pos]:
            pos += data[pos] + 1
        pos += 1
    assert data[pos] == 0x2C and data[10] & 0x80 and not data[pos + 9] & 0x80, "expected one global table"
    rgba = opaque_rgba(im)
    add(name, data, dict(outcome="decoded", width=im.width, height=im.height, bitsPerComponent=depth_for(size),
                         paletteSize=size, colourKey=None, hasAlpha=False, rgbaSha256=sha256(rgba)))


photo = Image.frombytes("RGB", (64, 48), photo_rgb(64, 48, seed=3))
pillow_gif("pillow_photo.gif", photo.quantize(256, dither=Image.Dither.NONE))
pillow_gif("pillow_bilevel.gif", photo.convert("L").point(lambda v: 255 if v > 128 else 0).convert("P"),
           interlace=False)

write_manifest(FOLDER, entries)
print(len(entries), "GIF fixtures")
