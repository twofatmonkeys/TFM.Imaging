"""WebP lossless encoding references: PNG sources and the size and SHA-256 of Pillow's (libwebp's)
lossless WebP of each at method 4 and the default quality, 80 (what HigherEffort writes), and, in
"pillowEfforts", at the other settings the encoder is used at: method 0 and quality 80 (the
default effort), and method 3 at quality 24 and method 4 at quality 32 (how libwebp codes the alpha
plane of a lossy file at methods 3 and 4: quality 8 times the method). The encoder is a port of
libwebp's lossless encoder at those methods with integer cost arithmetic, so the tests require the
same bytes, and separately hold the size to a margin of libwebp's, and round trip every source
exactly.

Pillow is asked for exact=True: libwebp otherwise zeroes the colour of fully transparent pixels,
which TFM.Imaging never does (its output must decode to exactly the pixels given), so the sizes
compare like with like. Only the size and hash are recorded, not Pillow's files.

Sources cover the transform choices: photo-like (predictor, cross-colour, subtract green), flat
colour diagrams with more than 256 colours, RGBA with an alpha ramp, palettes of 2, 16 and 256
colours (pixel bundling and colour indexing), grey, 1 x 1 and odd sizes; a gradient chart large
enough for method 0 to have more than eight histogram tiles, which is when it merges them by
entropy bin; and an alpha plane as libwebp hands it to the lossless coder for an ALPH chunk (the
alpha in green, every other channel zero). Each manifest entry: file, outcome "decoded", width,
height, mode, pillowLosslessSize and pillowLosslessSha256 with the settings used, and
pillowEfforts, a list of method, quality, size and sha256."""
import io
import PIL
from PIL import Image, features
from common import alpha_ramp, lcg, photo_rgb, rgba_from_rgb, sha256, write_bytes, write_manifest

FOLDER = "webp-lossless"
ENCODED_BY = f"Pillow {PIL.__version__}, libwebp {features.version('webp')}"
METHOD = 4
QUALITY = 80
# (method, quality) beside the above: the default effort, and the alpha plane's at methods 3 and 4.
EFFORTS = [(0, QUALITY), (3, 24), (4, 32)]
entries = []


def png(image):
    buf = io.BytesIO()
    image.save(buf, "PNG")
    return buf.getvalue()


def diagram(width, height, colours):
    """Flat colour boxes, lines and stripes in up to `colours` colours, like a chart or diagram."""
    noise = lcg(width * 31 + height)
    palette = [(next(noise), next(noise), next(noise)) for _ in range(colours)]
    image = Image.new("RGB", (width, height), (255, 255, 255))
    px = image.load()
    for y in range(height):
        for x in range(width):
            if (x // 24 + y // 18) % 3 == 0:
                px[x, y] = palette[(x // 24 * 7 + y // 18 * 3) % colours]
            elif y % 16 == 0 or x % 40 == 0:
                px[x, y] = palette[(x + y) % colours]
            elif 30 < x < width - 30 and 20 < y < 40:
                px[x, y] = palette[(x // 4) % colours]
    return image


def gradient_chart(width, height):
    """Flat areas and smooth gradients together: far more than 256 colours, but mostly smooth."""
    image = Image.new("RGB", (width, height))
    px = image.load()
    for y in range(height):
        for x in range(width):
            if y < height // 3:
                px[x, y] = (x * 255 // max(1, width - 1), 40, 200 - y)
            elif x < width // 2:
                px[x, y] = (230, 230, 240) if (x // 10 + y // 10) % 2 else (20, 90, 160)
            else:
                px[x, y] = (x % 256, (x * y) % 256 // 4 + 100, y * 255 // max(1, height - 1))
    return image


def palette_image(width, height, colours, seed):
    """Blocky shapes drawing on exactly `colours` colours, every one of them used."""
    noise = lcg(seed)
    palette = [(next(noise), next(noise), next(noise)) for _ in range(colours)]
    image = Image.new("RGB", (width, height))
    px = image.load()
    for y in range(height):
        for x in range(width):
            if colours == 2:
                i = 1 if (x // 6 + y // 5) % 2 == 0 or x == y else 0
            else:
                i = ((x // 3) * 5 + (y // 4) * 11 + (x * y // 64)) % colours
            px[x, y] = palette[i]
    for i in range(colours):  # make sure every colour appears
        px[i % width, (i // width) % height] = palette[i]
    return image


def rgba_ramp(width, height, seed):
    rgb = photo_rgb(width, height, seed=seed)
    return Image.frombytes("RGBA", (width, height), rgba_from_rgb(rgb, alpha_ramp(width, height)))


def alpha_plane(width, height):
    """What libwebp's lossless coder is given for an alpha plane: the alpha in green, the rest zero."""
    alpha = alpha_ramp(width, height)
    return Image.frombytes("RGBA", (width, height), bytes(v for a in alpha for v in (0, a, 0, 0)))


sources = {
    "photo_rgb_128x96": Image.frombytes("RGB", (128, 96), photo_rgb(128, 96, seed=21)),
    "photo_rgb_257x129": Image.frombytes("RGB", (257, 129), photo_rgb(257, 129, seed=22)),
    "grey_64x48": Image.frombytes("RGB", (64, 48), photo_rgb(64, 48, seed=23)).convert("L"),
    "diagram_200x120": diagram(200, 120, 40),
    "gradient_chart_160x100": gradient_chart(160, 100),
    "rgba_alpha_ramp_96x64": rgba_ramp(96, 64, 24),
    "palette_2_64x48": palette_image(64, 48, 2, 25),
    "palette_16_80x60": palette_image(80, 60, 16, 26),
    "palette_256_96x80": palette_image(96, 80, 256, 27),
    "rgb_1x1": Image.frombytes("RGB", (1, 1), bytes([200, 30, 90])),
    "rgba_1x1": Image.frombytes("RGBA", (1, 1), bytes([200, 30, 90, 128])),
    "gradient_chart_480x400": gradient_chart(480, 400),
    "alpha_plane_96x64": alpha_plane(96, 64),
}


def encode(image, method, quality):
    buf = io.BytesIO()
    image.save(buf, "WEBP", lossless=True, method=method, quality=quality, exact=True)
    data = buf.getvalue()
    if Image.open(io.BytesIO(data)).convert(image.mode).tobytes() != image.tobytes():
        raise SystemExit(f"Pillow's lossless WebP at method {method} does not round trip")
    return data



for name, image in sources.items():
    source_file = f"source_{name}.png"
    write_bytes(FOLDER, source_file, png(image))
    data = encode(image, METHOD, QUALITY)
    efforts = []
    for method, quality in EFFORTS:
        other = encode(image, method, quality)
        efforts.append({"method": method, "quality": quality, "size": len(other), "sha256": sha256(other)})
    entries.append({"file": source_file, "outcome": "decoded", "width": image.width, "height": image.height,
                    "mode": image.mode, "pillowLosslessSize": len(data), "pillowLosslessSha256": sha256(data), "pillowMethod": METHOD,
                    "pillowQuality": QUALITY, "pillowEfforts": efforts, "encodedBy": ENCODED_BY})

write_manifest(FOLDER, entries)
print(len(entries), "WebP lossless references,", ENCODED_BY)
for e in entries:
    print(f"  {e['file']}: {e['pillowLosslessSize']} bytes; " + ", ".join(f"m{x['method']} q{x['quality']} {x['size']}" for x in e["pillowEfforts"]))
