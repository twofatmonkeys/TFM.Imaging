"""ICO fixtures. Written by the small icon writer below rather than by Pillow, so every bit depth,
AND mask case and damaged directory can be made exactly; Pillow writes one ordinary icon as a
real-world check. Expected pixels are worked out here from the source pixels, following the rules
the decoder documents (the largest image, the deepest on a tie; a set AND mask bit is transparent
unless a 32-bit image carries alpha of its own), never from another decoder.

Each manifest entry records the outcome ("decoded" or "corrupt") and, for a decoded file, the
size, whether there is an alpha plane, and the SHA-256 of the image as canonical RGBA."""
import io
import struct
from PIL import Image
from common import lcg, photo_rgb, rgba_from_rgb, sha256, write_bytes, write_manifest

FOLDER = "ico"
entries = []


def u16(v):
    return struct.pack("<H", v & 0xFFFF)


def u32(v):
    return struct.pack("<I", v & 0xFFFFFFFF)


def pad4(row):
    return row + bytes(-len(row) % 4)


def pack_bits(values, bits):
    """Packs small integers into bytes, most significant bits first."""
    out = bytearray()
    acc = 0
    n = 0
    for v in values:
        acc = (acc << bits) | v
        n += bits
        if n == 8:
            out.append(acc)
            acc = n = 0
    if n:
        out.append(acc << (8 - n))
    return bytes(out)


def dib(width, height, bits, rows, mask_rows, palette=None, mask_rows_written=None):
    """A BITMAPINFOHEADER icon image. rows: top row first, each already in file byte order for
    the depth (indices, BGR or BGRA). mask_rows: top row first, one 0/1 per pixel. The header
    height counts the colour and mask rows together; both are stored bottom row first."""
    colours = len(palette) if palette else 0
    header = (u32(40) + struct.pack("<i", width) + struct.pack("<i", 2 * height) + u16(1) + u16(bits)
              + u32(0) + u32(0) + u32(0) + u32(0) + u32(colours) + u32(0))
    table = b"".join(bytes([b, g, r, 0]) for (r, g, b) in palette) if palette else b""
    colour = b"".join(pad4(r) for r in reversed(rows))
    masks = [pad4(pack_bits(m, 1)) for m in reversed(mask_rows)]
    if mask_rows_written is not None:
        masks = masks[:mask_rows_written]
    return header + table + colour + b"".join(masks)


def icon(images):
    """images: list of (dir_width, dir_height, bits, data, offset_override). An entry with an
    offset override claims 1000 bytes at that offset and contributes no data to the file."""
    out = bytearray(u16(0) + u16(1) + u16(len(images)))
    offset = 6 + 16 * len(images)
    blobs = []
    for (w, h, bits, data, override) in images:
        at = offset if override is None else override
        length = len(data) if override is None else 1000
        out += bytes([w & 0xFF, h & 0xFF, 0, 0]) + u16(1) + u16(bits) + u32(length) + u32(at)
        blobs.append(data)
        offset += len(data)
    for blob in blobs:
        out += blob
    return bytes(out)


def add(name, data, rgba=None, width=None, height=None, has_alpha=None, outcome="decoded"):
    write_bytes(FOLDER, name, data)
    entry = {"file": name, "outcome": outcome}
    if outcome == "decoded":
        entry.update({"width": width, "height": height, "hasAlpha": has_alpha, "rgbaSha256": sha256(rgba)})
    entries.append(entry)


def checker_mask(width, height):
    return [[(x + y) % 3 == 0 for x in range(width)] for y in range(height)]


def alpha_from_mask(mask):
    return bytes(0 if bit else 255 for row in mask for bit in row)


W, H = 7, 5
rgb = photo_rgb(W, H, seed=11)
mask = checker_mask(W, H)
mask_alpha = alpha_from_mask(mask)


def bgr_rows(source, width, height):
    return [b"".join(bytes([source[3 * (y * width + x) + 2], source[3 * (y * width + x) + 1], source[3 * (y * width + x)]])
                     for x in range(width)) for y in range(height)]


# 24-bit colour with an AND mask.
add("rgb24_mask.ico", icon([(W, H, 24, dib(W, H, 24, bgr_rows(rgb, W, H), mask), None)]),
    rgba_from_rgb(rgb, mask_alpha), W, H, True)

# Palette depths with an AND mask; indices cycle through the palette.
for bits in (1, 4, 8):
    count = 1 << bits
    palette = [((i * 53) & 0xFF, (i * 101) & 0xFF, (i * 197) & 0xFF) for i in range(min(count, 16))]
    noise = lcg(bits)
    indices = [[next(noise) % len(palette) for _ in range(W)] for _ in range(H)]
    rows = [pack_bits(r, bits) for r in indices]
    flat = bytearray()
    for r in indices:
        for i in r:
            flat += bytes(palette[i])
    add(f"indexed{bits}_mask.ico", icon([(W, H, bits, dib(W, H, bits, rows, mask, palette), None)]),
        rgba_from_rgb(bytes(flat), mask_alpha), W, H, True)

# 32-bit with alpha of its own: the AND mask, set everywhere here, is ignored.
alpha = bytes((x * 255 // (W - 1)) for y in range(H) for x in range(W))
bgra = [b"".join(bytes([rgb[3 * (y * W + x) + 2], rgb[3 * (y * W + x) + 1], rgb[3 * (y * W + x)], alpha[y * W + x]])
                 for x in range(W)) for y in range(H)]
all_set = [[True] * W for _ in range(H)]
add("rgba32_alpha.ico", icon([(W, H, 32, dib(W, H, 32, bgra, all_set), None)]),
    rgba_from_rgb(rgb, alpha), W, H, True)

# 32-bit whose alpha bytes are all zero: the AND mask decides.
bgr0 = [b"".join(bytes([rgb[3 * (y * W + x) + 2], rgb[3 * (y * W + x) + 1], rgb[3 * (y * W + x)], 0]) for x in range(W)) for y in range(H)]
add("rgba32_zero_alpha_mask.ico", icon([(W, H, 32, dib(W, H, 32, bgr0, mask), None)]),
    rgba_from_rgb(rgb, mask_alpha), W, H, True)

# An AND mask that is all clear leaves an opaque image with no alpha plane.
clear = [[False] * W for _ in range(H)]
add("rgb24_opaque.ico", icon([(W, H, 24, dib(W, H, 24, bgr_rows(rgb, W, H), clear), None)]),
    rgba_from_rgb(rgb), W, H, False)

# The mask stops after two of its (bottom-up) rows: the rows it does not reach are opaque.
truncated_alpha = bytearray(rgba_from_rgb(rgb, mask_alpha)[3::4])
for y in range(H - 2):
    for x in range(W):
        truncated_alpha[y * W + x] = 255
add("rgb24_truncated_mask.ico", icon([(W, H, 24, dib(W, H, 24, bgr_rows(rgb, W, H), mask, mask_rows_written=2), None)]),
    rgba_from_rgb(rgb, bytes(truncated_alpha)), W, H, True)

# A PNG image inside the icon.
png_rgba = rgba_from_rgb(rgb, alpha)
buf = io.BytesIO()
Image.frombytes("RGBA", (W, H), png_rgba).save(buf, "PNG")
add("png_entry.ico", icon([(W, H, 32, buf.getvalue(), None)]), png_rgba, W, H, True)

# Several images: the largest wins, and of two the same size, the deeper.
small = photo_rgb(3, 2, seed=5)
big_rgb = photo_rgb(9, 6, seed=6)
big_alpha = bytes(((x + y) * 20) & 0xFF for y in range(6) for x in range(9))
big_bgra = [b"".join(bytes([big_rgb[3 * (y * 9 + x) + 2], big_rgb[3 * (y * 9 + x) + 1], big_rgb[3 * (y * 9 + x)], big_alpha[y * 9 + x]])
                     for x in range(9)) for y in range(6)]
add("choose_largest_deepest.ico", icon([
    (3, 2, 24, dib(3, 2, 24, bgr_rows(small, 3, 2), checker_mask(3, 2)), None),
    (9, 6, 24, dib(9, 6, 24, bgr_rows(big_rgb, 9, 6), checker_mask(9, 6)), None),
    (9, 6, 32, dib(9, 6, 32, big_bgra, checker_mask(9, 6)), None),
]), rgba_from_rgb(big_rgb, big_alpha), 9, 6, True)

# The directory claims a larger image whose data lies past the end of the file: it is passed over.
add("entry_outside_file.ico", icon([
    (64, 64, 32, b"", 1 << 20),
    (W, H, 24, dib(W, H, 24, bgr_rows(rgb, W, H), mask), None),
]), rgba_from_rgb(rgb, mask_alpha), W, H, True)

# Damaged files.
add("no_image_inside_file.ico", icon([(W, H, 24, b"", 1 << 20)]), outcome="corrupt")
core = bytearray(dib(W, H, 24, bgr_rows(rgb, W, H), mask))
core[0:4] = u32(12)
add("core_header.ico", icon([(W, H, 24, bytes(core), None)]), outcome="corrupt")
add("header_truncated.ico", icon([(W, H, 24, dib(W, H, 24, bgr_rows(rgb, W, H), mask)[:30], None)]), outcome="corrupt")

# A real-world writer: Pillow, two sizes. Pillow writes each size as a PNG; the 32 x 32 one is chosen.
source = Image.frombytes("RGBA", (W, H), png_rgba).resize((32, 32), Image.NEAREST)
buf = io.BytesIO()
source.save(buf, "ICO", sizes=[(16, 16), (32, 32)])
assert Image.open(io.BytesIO(buf.getvalue())).convert("RGBA").tobytes() == source.tobytes()
add("pillow_two_sizes.ico", buf.getvalue(), source.tobytes(), 32, 32, True)

write_manifest(FOLDER, entries)
print(len(entries), "ICO fixtures")
