"""BMP fixtures. Written by the small BMP encoder below rather than by Pillow, so every header
version, bit mask layout, RLE escape and damaged case can be made exactly. The expected pixels are
worked out here from the source pixels, following the rules the decoder documents, and never from
another decoder. Pillow writes three ordinary files and double checks some of the encoder's.

Each manifest entry records the outcome ("decoded", "corrupt" or "unsupported") and, for a decoded
file, the size, colour model, bits per component, palette size, whether there is an alpha plane,
the declared resolution, and the SHA-256 of the image as canonical RGBA (see Canonical.ToRgba in
the tests)."""
import io
import struct
from PIL import Image
from common import lcg, photo_rgb, sha256, write_bytes, write_manifest

FOLDER = "bmp"
entries = []


# ---- encoder ----------------------------------------------------------------------------------

def u16(v):
    return struct.pack("<H", v & 0xFFFF)


def u32(v):
    return struct.pack("<I", v & 0xFFFFFFFF)


def i32(v):
    return struct.pack("<i", v)


def info_header(size, width, height, bpp, compression=0, ppm=(0, 0), colours_used=0, masks=(0, 0, 0, 0)):
    """BITMAPINFOHEADER and V2 to V5, cut to `size`."""
    h = (u32(size) + i32(width) + i32(height) + u16(1) + u16(bpp) + u32(compression) + u32(0)
         + i32(ppm[0]) + i32(ppm[1]) + u32(colours_used) + u32(0))
    h += b"".join(u32(m) for m in masks)
    h += b"BGRs" + bytes(36) + bytes(12)
    h += u32(4) + u32(0) + u32(0) + u32(0)
    assert len(h) == 124
    return h[:size]


def os2_header(size, width, height, bpp, compression=0, ppm=(0, 0), colours_used=0):
    """OS/2 2.x BITMAPINFOHEADER2, cut to `size`."""
    h = (u32(size) + i32(width) + i32(height) + u16(1) + u16(bpp) + u32(compression) + u32(0)
         + i32(ppm[0]) + i32(ppm[1]) + u32(colours_used) + u32(0))
    h += u16(0) + u16(0) + u16(0) + u16(0) + u32(0) + u32(0) + u32(0) + u32(0)
    assert len(h) == 64
    return h[:size]


def core_header(width, height, bpp):
    return u32(12) + u16(width) + u16(height) + u16(1) + u16(bpp)


def assemble(dib, after_header, pixel_data, pixel_offset=None):
    """File header, info header, then masks, palette and any gap, then the pixels."""
    natural = 14 + len(dib) + len(after_header)
    offset = natural if pixel_offset is None else pixel_offset
    body = dib + after_header + pixel_data
    return b"BM" + u32(14 + len(body)) + u16(0) + u16(0) + u32(offset) + body


def palette_bytes(colours, entry=4, reserved=0):
    out = bytearray()
    for r, g, b in colours:
        out += bytes([b, g, r])
        if entry == 4:
            out.append(reserved)
    return bytes(out)


def make_palette(n, seed):
    rnd = lcg(seed)
    return [(next(rnd), next(rnd), next(rnd)) for _ in range(n)]


def index_rows(width, height, colours, seed):
    rnd = lcg(seed)
    return [[next(rnd) % colours for _ in range(width)] for _ in range(height)]


def pack_bits(values, bpp):
    out = bytearray()
    acc = count = 0
    for v in values:
        acc = (acc << bpp) | v
        count += bpp
        if count == 8:
            out.append(acc)
            acc = count = 0
    if count:
        out.append(acc << (8 - count))
    return bytes(out)


def pad4(row):
    return row + bytes(-len(row) % 4)


def file_order(rows, top_down):
    return rows if top_down else rows[::-1]


def pack_indexed(rows, bpp, top_down=False):
    return b"".join(pad4(pack_bits(r, bpp)) for r in file_order(rows, top_down))


def pack_bgr24(rows, top_down=False):
    return b"".join(pad4(b"".join(bytes([b, g, r]) for r, g, b in row)) for row in file_order(rows, top_down))


def pack_words(rows, nbytes, top_down=False):
    fmt = "<H" if nbytes == 2 else "<I"
    return b"".join(pad4(b"".join(struct.pack(fmt, v) for v in row)) for row in file_order(rows, top_down))


def rgb_rows(width, height, seed):
    flat = photo_rgb(width, height, seed)
    return [[tuple(flat[3 * (y * width + x):3 * (y * width + x) + 3]) for x in range(width)] for y in range(height)]


# ---- expected ---------------------------------------------------------------------------------

def scale(v, bits):
    """A channel of `bits` bits to 8: scaled when narrower, the high 8 bits when wider."""
    if bits == 0:
        return 0
    if bits > 8:
        return v >> (bits - 8)
    top = (1 << bits) - 1
    return (v * 255 + top // 2) // top


def settle_alpha(alpha):
    """Alpha that is zero everywhere means opaque; returns the plane, or None when opaque."""
    if alpha is None or all(a == 0 for row in alpha for a in row):
        return None
    return alpha


def finish(colours, alpha):
    """colours: rows top first of (r, g, b). alpha: rows top first, or None for opaque."""
    out = bytearray()
    for y, row in enumerate(colours):
        for x, (r, g, b) in enumerate(row):
            out += bytes([r, g, b, 255 if alpha is None else alpha[y][x]])
    has_alpha = alpha is not None and any(a != 255 for row in alpha for a in row)
    return bytes(out), has_alpha


def padded(palette, bpp):
    return palette[:1 << bpp] + [(0, 0, 0)] * ((1 << bpp) - min(len(palette), 1 << bpp))


def decoded(name, data, width, height, colour, bpc, colours, alpha=None, palette_size=0, resolution=None, pillow=False,
            pillow_tolerance=0):
    rgba, has_alpha = finish(colours, alpha)
    write_bytes(FOLDER, name, data)
    entries.append({
        "file": name, "outcome": "decoded", "width": width, "height": height, "colour": colour,
        "bitsPerComponent": bpc, "paletteSize": palette_size, "hasAlpha": has_alpha,
        "resolution": resolution, "rgbaSha256": sha256(rgba)})
    if pillow:
        check_with_pillow(name, data, rgba, pillow_tolerance)


def failed(name, data, outcome):
    write_bytes(FOLDER, name, data)
    entries.append({"file": name, "outcome": outcome})


def check_with_pillow(name, data, rgba, tolerance=0):
    """Pillow's decoder must agree on colour (Pillow has no transparency for these files). Pillow
    widens a 5 or 6-bit channel by rounding down, where the decoder rounds to nearest, so scaled
    channels may differ by one level."""
    im = Image.open(io.BytesIO(data)).convert("RGB")
    got = im.tobytes()
    want = bytes(b for i, b in enumerate(rgba) if i % 4 != 3)
    if len(got) != len(want) or any(abs(a - b) > tolerance for a, b in zip(got, want)):
        raise SystemExit(f"{name}: Pillow disagrees with the expected pixels")


# ---- palette images ---------------------------------------------------------------------------

def indexed_case(name, width, height, bpp, colours, seed, header="info", header_size=40, top_down=False,
                 colours_used=0, declared_entries=None, pixel_offset=None, gap=b"", reserved=0, ppm=(0, 0),
                 pillow=False):
    """colours: palette entries written; declared_entries limits the indices used (default all)."""
    palette = make_palette(colours, seed)
    used = declared_entries if declared_entries is not None else colours
    rows = index_rows(width, height, used, seed + 1)
    pixels = pack_indexed(rows, bpp, top_down)
    h = -height if top_down else height
    if header == "core":
        dib, entry = core_header(width, height, bpp), 3
    elif header == "os2":
        dib, entry = os2_header(header_size, width, h, bpp, colours_used=colours_used, ppm=ppm), 4
    else:
        dib, entry = info_header(header_size, width, h, bpp, colours_used=colours_used, ppm=ppm), 4
    data = assemble(dib, palette_bytes(palette, entry, reserved) + gap, pixels, pixel_offset)
    pal = padded(palette, bpp)
    expect = [[pal[i] for i in row] for row in rows]
    resolution = [ppm[0] / 100, ppm[1] / 100] if ppm[0] > 0 and ppm[1] > 0 and header != "core" else None
    decoded(name, data, width, height, "Indexed", bpp, expect, palette_size=1 << bpp, resolution=resolution, pillow=pillow)


indexed_case("pal1.bmp", 37, 13, 1, 2, 11, pillow=True)
indexed_case("pal2.bmp", 21, 7, 2, 4, 12)
indexed_case("pal4.bmp", 19, 11, 4, 16, 13, pillow=True)
indexed_case("pal8.bmp", 33, 17, 8, 256, 14, ppm=(2835, 2835), pillow=True)
indexed_case("pal8_top_down.bmp", 33, 17, 8, 256, 15, top_down=True, pillow=True)
indexed_case("pal8_core.bmp", 29, 9, 8, 256, 16, header="core", pillow=True)
indexed_case("pal4_core.bmp", 15, 6, 4, 16, 17, header="core")
indexed_case("pal8_os2.bmp", 26, 10, 8, 256, 18, header="os2", header_size=64, ppm=(3780, 3780))
indexed_case("pal8_reserved_byte_set.bmp", 12, 5, 8, 256, 19, reserved=0x7F)
indexed_case("pal8_gap_before_pixels.bmp", 17, 6, 8, 256, 20, gap=b"\xAA" * 10)

# A palette of 20 entries for 8-bit indices: indices past it are black.
palette20 = make_palette(20, 21)
rows = index_rows(23, 8, 256, 22)
data = assemble(info_header(40, 23, 8, 8, colours_used=20), palette_bytes(palette20), pack_indexed(rows, 8))
pal = padded(palette20, 8)
decoded("pal8_short_palette.bmp", data, 23, 8, "Indexed", 8, [[pal[i] for i in r] for r in rows], palette_size=256)

# More colours declared than 4 bits can index: capped at 16.
palette16 = make_palette(16, 23)
rows = index_rows(9, 4, 16, 24)
data = assemble(info_header(40, 9, 4, 4, colours_used=300), palette_bytes(palette16), pack_indexed(rows, 4))
decoded("pal4_colours_used_too_many.bmp", data, 9, 4, "Indexed", 4, [[palette16[i] for i in r] for r in rows], palette_size=16)

# 256 colours implied, but the pixels start after 40 entries: the palette is those 40.
palette40 = make_palette(40, 25)
rows = index_rows(14, 5, 256, 26)
data = assemble(info_header(40, 14, 5, 8), palette_bytes(palette40), pack_indexed(rows, 8))
pal = padded(palette40, 8)
decoded("pal8_offset_limits_palette.bmp", data, 14, 5, "Indexed", 8, [[pal[i] for i in r] for r in rows], palette_size=256)

# A pixel offset of 0 (into the headers): the pixels follow the palette.
palette4 = make_palette(16, 27)
rows = index_rows(10, 3, 16, 28)
data = assemble(info_header(40, 10, 3, 4), palette_bytes(palette4), pack_indexed(rows, 4), pixel_offset=0)
decoded("pixel_offset_zero.bmp", data, 10, 3, "Indexed", 4, [[palette4[i] for i in r] for r in rows], palette_size=16)


# ---- 24-bit -----------------------------------------------------------------------------------

def rgb24_case(name, width, height, seed, header="info", header_size=40, top_down=False, ppm=(0, 0),
               colours_used=0, pillow=False):
    rows = rgb_rows(width, height, seed)
    pixels = pack_bgr24(rows, top_down)
    h = -height if top_down else height
    after = b""
    if header == "core":
        dib = core_header(width, height, 24)
    elif header == "os2":
        dib = os2_header(header_size, width, h, 24, ppm=ppm)
    else:
        dib = info_header(header_size, width, h, 24, ppm=ppm, colours_used=colours_used)
        after = palette_bytes(make_palette(colours_used, seed)) if colours_used else b""
    data = assemble(dib, after, pixels)
    resolution = [ppm[0] / 100, ppm[1] / 100] if ppm[0] > 0 and ppm[1] > 0 else None
    decoded(name, data, width, height, "Rgb", 8, rows, resolution=resolution, pillow=pillow)


rgb24_case("rgb24.bmp", 23, 11, 31, ppm=(2835, 2835), pillow=True)
rgb24_case("rgb24_top_down.bmp", 23, 11, 32, top_down=True, pillow=True)
rgb24_case("rgb24_core.bmp", 13, 7, 33, header="core", pillow=True)
rgb24_case("rgb24_os2_16.bmp", 13, 7, 34, header="os2", header_size=16)
rgb24_case("rgb24_v5.bmp", 18, 9, 35, header_size=124, pillow=True)
rgb24_case("rgb24_optional_palette.bmp", 11, 5, 36, colours_used=4)

# The last row's padding missing, as writers that forget it leave it: every pixel is there.
rows = rgb_rows(23, 6, 37)
full = assemble(info_header(40, 23, 6, 24), b"", pack_bgr24(rows))
decoded("rgb24_last_row_unpadded.bmp", full[:-(-(23 * 3) % 4)], 23, 6, "Rgb", 8, rows)


# ---- bit masks --------------------------------------------------------------------------------

def masked_case(name, width, height, bpp, masks, seed, header_size=40, compression=3, alpha_values=None,
                top_down=False, header_masks=None, pillow=False):
    """masks: (r, g, b, a). Unused bits carry noise, which must be ignored. alpha_values(x, y) gives
    the alpha field value when the alpha mask is set; otherwise it is random."""
    rnd = lcg(seed)
    r_m, g_m, b_m, a_m = masks
    used = r_m | g_m | b_m | a_m
    full = (1 << bpp) - 1
    words, colours, alpha = [], [], []
    for y in range(height):
        wrow, crow, arow = [], [], []
        for x in range(width):
            noise = (next(rnd) << 24 | next(rnd) << 16 | next(rnd) << 8 | next(rnd)) & full & ~used
            px, rgb = noise, []
            for m in (r_m, g_m, b_m):
                bits, shift = bin(m).count("1"), (m & -m).bit_length() - 1 if m else 0
                v = (next(rnd) << 8 | next(rnd)) % (1 << bits) if m else 0
                px |= v << shift
                rgb.append(scale(v, bits))
            if a_m:
                bits, shift = bin(a_m).count("1"), (a_m & -a_m).bit_length() - 1
                v = alpha_values(x, y) if alpha_values else (next(rnd) << 8 | next(rnd)) % (1 << bits)
                px |= v << shift
                arow.append(scale(v, bits))
            wrow.append(px)
            crow.append(tuple(rgb))
        words.append(wrow)
        colours.append(crow)
        alpha.append(arow)
    h = -height if top_down else height
    in_header = masks if header_masks is None else header_masks
    if header_size >= 52:
        dib, after = info_header(header_size, width, h, bpp, compression, masks=in_header), b""
    else:
        dib = info_header(header_size, width, h, bpp, compression)
        after = b"".join(u32(m) for m in (masks if compression == 6 else masks[:3]))
    data = assemble(dib, after, pack_words(words, bpp // 8, top_down))
    decoded(name, data, width, height, "Rgb", 8, colours, settle_alpha(alpha if a_m else None), pillow=pillow,
            pillow_tolerance=1)


masked_case("rgb16_565.bmp", 17, 9, 16, (0xF800, 0x07E0, 0x001F, 0), 41, pillow=True)
masked_case("rgb16_444.bmp", 13, 5, 16, (0x0F00, 0x00F0, 0x000F, 0), 42)
masked_case("rgb16_4444_alpha_v3.bmp", 13, 7, 16, (0x0F00, 0x00F0, 0x000F, 0xF000), 43, header_size=56)
masked_case("rgb16_1555_alphabitfields.bmp", 12, 6, 16, (0x7C00, 0x03E0, 0x001F, 0x8000), 44, compression=6)
masked_case("rgb32_bgr_order.bmp", 11, 6, 32, (0x000000FF, 0x0000FF00, 0x00FF0000, 0), 45)
masked_case("rgb32_101010.bmp", 10, 5, 32, (0x3FF00000, 0x000FFC00, 0x000003FF, 0), 46)
masked_case("rgb32_v5_argb.bmp", 16, 8, 32, (0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000), 47, header_size=124,
            alpha_values=lambda x, y: x * 255 // 15, top_down=True)
masked_case("rgb32_v5_alpha_all_zero.bmp", 9, 4, 32, (0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000), 48,
            header_size=124, alpha_values=lambda x, y: 0)
masked_case("rgb16_565_v4.bmp", 9, 4, 16, (0xF800, 0x07E0, 0x001F, 0), 49, header_size=108)


def default_case(name, width, height, bpp, seed, header_size=40, alpha_values=None, header_masks=(0, 0, 0, 0),
                 compression=0, file_masks=None):
    """BI_RGB 16 and 32-bit (or BI_BITFIELDS with empty masks): the default 5-5-5 and 8-8-8-8 layouts.
    Header masks, where the header has room for them, are noise that BI_RGB ignores."""
    rnd = lcg(seed)
    words, colours, alpha = [], [], []
    for y in range(height):
        wrow, crow, arow = [], [], []
        for x in range(width):
            if bpp == 16:
                r, g, b, top = next(rnd) & 31, next(rnd) & 31, next(rnd) & 31, next(rnd) & 1
                wrow.append(top << 15 | r << 10 | g << 5 | b)
                crow.append((scale(r, 5), scale(g, 5), scale(b, 5)))
            else:
                r, g, b = next(rnd), next(rnd), next(rnd)
                a = alpha_values(x, y) if alpha_values else 0
                wrow.append(a << 24 | r << 16 | g << 8 | b)
                crow.append((r, g, b))
                arow.append(a)
        words.append(wrow)
        colours.append(crow)
        alpha.append(arow)
    after = b"".join(u32(m) for m in file_masks) if file_masks else b""
    data = assemble(info_header(header_size, width, height, bpp, compression, masks=header_masks), after, pack_words(words, bpp // 8))
    has_alpha_mask = bpp == 32 and compression == 0
    decoded(name, data, width, height, "Rgb", 8, colours, settle_alpha(alpha if has_alpha_mask else None))


default_case("rgb16_555.bmp", 15, 7, 16, 51)
default_case("rgb32_zero_alpha.bmp", 14, 6, 32, 52)
default_case("rgb32_alpha.bmp", 14, 6, 32, 53, alpha_values=lambda x, y: (x * 37 + y * 11) % 256)
default_case("rgb32_alpha_all_opaque.bmp", 14, 6, 32, 54, alpha_values=lambda x, y: 255)
default_case("rgb32_v4_header_masks_ignored.bmp", 8, 4, 32, 55, header_size=108,
             alpha_values=lambda x, y: 128, header_masks=(0xFF, 0xFF00, 0xFF0000, 0))
default_case("rgb32_bitfields_empty_masks.bmp", 8, 4, 32, 56, compression=3, file_masks=(0, 0, 0))


# ---- RLE --------------------------------------------------------------------------------------

def rle_case(name, width, height, bpp, ops, palette_n=None, seed=60, os2=False, top_down=False, cut=None, pillow=False):
    """ops: ("run", n, v), ("lit", [values]), ("eol",), ("eob",), ("delta", dx, dy). For RLE4, a
    run's v is (hi, lo); for RLE24, values are (r, g, b). The expected image follows the decoder's
    rules: a run past the row's end is cut there, and unwritten pixels are 0 and transparent."""
    stream = bytearray()
    canvas = [[None] * width for _ in range(height)]
    x = y = 0
    done = False
    for op in (ops if cut is None else ops[:cut]):
        kind = op[0]
        if kind == "run":
            n, v = op[1], op[2]
            if bpp == 4:
                stream += bytes([n, v[0] << 4 | v[1]])
                values = [v[i & 1] for i in range(n)]
            elif bpp == 24:
                stream += bytes([n, v[2], v[1], v[0]])
                values = [v] * n
            else:
                stream += bytes([n, v])
                values = [v] * n
        elif kind == "lit":
            values = op[1]
            if bpp == 4:
                body = pack_bits(values, 4)
            elif bpp == 24:
                body = b"".join(bytes([b, g, r]) for r, g, b in values)
            else:
                body = bytes(values)
            stream += bytes([0, len(values)]) + body + bytes(len(body) % 2)
        elif kind == "eol":
            stream += b"\0\0"
        elif kind == "eob":
            stream += b"\0\1"
        elif kind == "delta":
            stream += bytes([0, 2, op[1], op[2]])

        if done:
            continue
        if kind in ("run", "lit"):
            for v in values:
                if x < width and y < height:
                    canvas[y][x] = v
                    x += 1
        elif kind == "eol":
            x, y = 0, y + 1
        elif kind == "eob":
            done = True
        elif kind == "delta":
            x, y = min(x + op[1], width), y + op[2]
            if y >= height:
                done = True

    if bpp == 24:
        dib = os2_header(64, width, -height if top_down else height, 24, compression=4)
        palette = []
    else:
        palette = make_palette(palette_n or (1 << bpp), seed)
        compression = 1 if bpp == 8 else 2
        h = -height if top_down else height
        dib = (os2_header(64, width, h, bpp, compression) if os2 else info_header(40, width, h, bpp, compression))
    data = assemble(dib, palette_bytes(palette), bytes(stream))

    rows = canvas if top_down else canvas[::-1]
    if bpp == 24:
        colours = [[v if v is not None else (0, 0, 0) for v in row] for row in rows]
    else:
        pal = padded(palette, bpp)
        colours = [[pal[v if v is not None else 0] for v in row] for row in rows]
    alpha = [[0 if v is None else 255 for v in row] for row in rows]
    if all(a == 255 for row in alpha for a in row):
        alpha = None
    colour = "Rgb" if bpp == 24 else "Indexed"
    decoded(name, data, width, height, colour, 8 if bpp == 24 else bpp, colours, alpha,
            palette_size=0 if bpp == 24 else 1 << bpp, pillow=pillow)


W, H = 12, 5
full_rows8 = []
for row in range(H):
    full_rows8 += [("run", 4, row * 10 + 1), ("lit", [row, row + 100, row + 200, 7, 8]), ("run", 3, 250), ("eol",)]
rle_case("rle8.bmp", W, H, 8, full_rows8 + [("eob",)], pillow=True)
rle_case("rle8_top_down.bmp", W, H, 8, full_rows8 + [("eob",)], top_down=True)
rle_case("rle8_no_eol_last_row.bmp", W, H, 8, full_rows8[:-1] + [("eob",)])
rle_case("rle8_delta.bmp", W, H, 8,
         [("run", 3, 5), ("delta", 4, 1), ("run", 2, 9), ("eol",), ("lit", [1, 2, 3]), ("delta", 2, 0), ("run", 2, 4),
          ("eol",), ("run", 12, 6), ("eol",), ("eob",)])
rle_case("rle8_early_eob.bmp", W, H, 8, full_rows8[:6] + [("run", 5, 3), ("eob",)])
rle_case("rle8_no_eob.bmp", W, H, 8, full_rows8[:9])
rle_case("rle8_run_past_row_end.bmp", W, H, 8, [("run", 200, 17), ("eol",), ("lit", [1] * 15), ("eol",)] + full_rows8[8:])
rle_case("rle8_delta_off_image.bmp", W, H, 8, [("run", 6, 2), ("delta", 1, 9), ("run", 4, 3)])
rle_case("rle8_small_palette.bmp", W, H, 8, [("run", 12, 3), ("eol",), ("run", 12, 99), ("eol",)] * 2 + [("run", 12, 1), ("eob",)], palette_n=4)
rle_case("rle8_os2.bmp", W, H, 8, full_rows8 + [("eob",)], os2=True)

full_rows4 = []
for row in range(H):
    full_rows4 += [("run", 5, (row, 15 - row)), ("lit", [1, 2, 3, 4, 5]), ("run", 2, (9, 9)), ("eol",)]
rle_case("rle4.bmp", W, H, 4, full_rows4 + [("eob",)], pillow=True)
rle_case("rle4_delta.bmp", W, H, 4, [("run", 3, (1, 2)), ("delta", 3, 2), ("lit", [7, 8, 9, 10]), ("eol",), ("run", 12, (4, 4)), ("eob",)])
rle_case("rle4_odd_literals.bmp", W, H, 4, [("lit", [1, 2, 3]), ("lit", [4, 5, 6, 7, 8, 9, 10]), ("run", 2, (11, 12)), ("eol",)] * H + [("eob",)])

full_rows24 = []
for row in range(H):
    full_rows24 += [("run", 4, (row * 40, 200, 30)), ("lit", [(1, 2, 3), (250, 0, 7), (9, 99, 199)]), ("run", 5, (0, 0, 255)), ("eol",)]
rle_case("rle24.bmp", W, H, 24, full_rows24 + [("eob",)])
rle_case("rle24_delta.bmp", W, H, 24, [("run", 4, (10, 20, 30)), ("delta", 2, 1), ("lit", [(1, 1, 1), (2, 2, 2), (3, 3, 3), (4, 4, 4), (5, 5, 5)]), ("eob",)])


# ---- data that stops early --------------------------------------------------------------------

# Bottom-up: the rows the file stores last are the top of the image, so the top rows are missing.
palette = make_palette(256, 70)
rows = index_rows(10, 6, 256, 71)
full = assemble(info_header(40, 10, 6, 8), palette_bytes(palette), pack_indexed(rows, 8))
# 10 pixels a row, stored in 12 bytes: cutting 29 bytes leaves the first 3 rows the file stores.
cut = full[:-(2 * 12 + 5)]
colours = [[palette[0]] * 10 if y < 3 else [palette[i] for i in rows[y]] for y in range(6)]
alpha = [[0] * 10 if y < 3 else [255] * 10 for y in range(6)]
decoded("pal8_truncated.bmp", cut, 10, 6, "Indexed", 8, colours, alpha, palette_size=256)

# Top-down, alpha bytes all zero: the 2 rows present are opaque, the 2 missing are transparent.
rnd = lcg(72)
words = [[next(rnd) << 16 | next(rnd) << 8 | next(rnd) for _ in range(5)] for _ in range(4)]
full = assemble(info_header(40, 5, -4, 32), b"", pack_words(words, 4, top_down=True))
cut = full[:-(5 * 4 + 3)]
colours = [[((w >> 16) & 255, (w >> 8) & 255, w & 255) for w in words[y]] if y < 2 else [(0, 0, 0)] * 5 for y in range(4)]
decoded("rgb32_zero_alpha_truncated.bmp", cut, 5, 4, "Rgb", 8, colours, [[255] * 5 if y < 2 else [0] * 5 for y in range(4)])

palette = make_palette(16, 73)
header_only = assemble(info_header(40, 6, 2, 4), palette_bytes(palette), b"")
decoded("header_only.bmp", header_only, 6, 2, "Indexed", 4, [[palette[0]] * 6] * 2, [[0] * 6] * 2, palette_size=16)


# ---- Pillow's own files -----------------------------------------------------------------------

def pillow_case(name, im, colour, bpc, palette_size=0):
    buf = io.BytesIO()
    im.save(buf, "BMP")
    rgba = im.convert("RGBA")
    width, height = im.size
    flat = rgba.tobytes()
    colours = [[tuple(flat[4 * (y * width + x):4 * (y * width + x) + 3]) for x in range(width)] for y in range(height)]
    alpha = [[flat[4 * (y * width + x) + 3] for x in range(width)] for y in range(height)] if im.mode == "RGBA" else None
    data = buf.getvalue()
    ppm = struct.unpack_from("<ii", data, 38)
    resolution = [ppm[0] / 100, ppm[1] / 100] if ppm[0] > 0 and ppm[1] > 0 else None
    decoded(name, data, width, height, colour, bpc, colours, settle_alpha(alpha), palette_size, resolution)


photo = Image.frombytes("RGB", (31, 14), photo_rgb(31, 14, 80))
pillow_case("pillow_rgb.bmp", photo, "Rgb", 8)
pillow_case("pillow_p.bmp", photo.quantize(200), "Indexed", 8, 256)
with_alpha = photo.copy()
with_alpha.putalpha(Image.linear_gradient("L").resize((31, 14)))
pillow_case("pillow_rgba.bmp", with_alpha, "Rgb", 8)


# ---- corrupt and unsupported ------------------------------------------------------------------

def plain(width=4, height=2, bpp=24, compression=0, header=None, after=b"", pixels=None, offset=None):
    dib = header if header is not None else info_header(40, width, height, bpp, compression)
    return assemble(dib, after, pixels if pixels is not None else bytes(64), offset)


pal16 = palette_bytes(make_palette(16, 90))
failed("zero_width.bmp", plain(width=0), "corrupt")
failed("zero_height.bmp", plain(height=0), "corrupt")
failed("negative_width.bmp", plain(width=-4), "corrupt")
failed("height_int_min.bmp", plain(header=info_header(40, 4, -2147483648, 24)), "corrupt")
failed("bits_per_pixel_7.bmp", plain(bpp=7), "corrupt")
failed("core_16_bit.bmp", plain(header=core_header(4, 2, 16)), "corrupt")
failed("bitfields_8_bit.bmp", plain(bpp=8, compression=3, after=bytes(12) + palette_bytes(make_palette(256, 91))), "corrupt")
failed("rle8_at_4_bit.bmp", plain(bpp=4, compression=1, after=pal16), "corrupt")
failed("unknown_compression.bmp", plain(compression=9), "corrupt")
failed("masks_overlap.bmp", plain(bpp=16, compression=3, after=u32(0xF800) + u32(0x0FE0) + u32(0x001F)), "corrupt")
failed("mask_not_one_run.bmp", plain(bpp=16, compression=3, after=u32(0xF0F0) + u32(0x0700) + u32(0x000F)), "corrupt")
failed("mask_wider_than_pixel.bmp", plain(bpp=16, compression=3, after=u32(0xF0000) + u32(0x07E0) + u32(0x001F)), "corrupt")
failed("masks_truncated.bmp", plain(bpp=16, compression=3, pixels=b"")[:14 + 40 + 6], "corrupt")
failed("info_header_truncated.bmp", plain()[:30], "corrupt")
failed("palette_truncated.bmp", plain(bpp=8, pixels=b"", after=palette_bytes(make_palette(100, 92)))[:14 + 40 + 50], "corrupt")
failed("no_palette.bmp", plain(bpp=8, offset=14 + 40), "corrupt")
failed("pixel_offset_past_end.bmp", plain(offset=100000), "corrupt")
failed("os2_unknown_compression.bmp", plain(header=os2_header(64, 4, 2, 24, compression=5)), "corrupt")

failed("bi_jpeg.bmp", plain(bpp=0, compression=4), "unsupported")
failed("bi_png.bmp", plain(bpp=0, compression=5), "unsupported")
failed("os2_huffman.bmp", plain(header=os2_header(64, 4, 2, 1, compression=3), after=palette_bytes(make_palette(2, 93))), "unsupported")
failed("windows_huffman.bmp", plain(bpp=1, compression=3, after=palette_bytes(make_palette(2, 94))), "unsupported")
failed("bits_per_pixel_64.bmp", plain(bpp=64), "unsupported")
failed("cmyk.bmp", plain(bpp=32, compression=11), "unsupported")

write_manifest(FOLDER, entries)
print(len(entries), "BMP fixtures")
