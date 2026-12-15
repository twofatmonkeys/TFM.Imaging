"""Benchmark corpus: realistic sized images in every variant the decoders handle.

Generated on demand (it is large and gitignored):  python generate_corpus.py
Writes benchmarks/corpus/out/<size>/<name>.<ext>. Content is deterministic.

Three kinds of content, because they exercise decoders differently:
  photo   - smooth multi-scale texture with noise, compresses like a photograph
  diagram - flat colour regions and thin lines, like charts, logos and screenshots in documents
  lineart - black and white, like scanned or faxed pages
"""
import io
import os
import random

from PIL import Image, ImageDraw, ImageFilter, TiffImagePlugin

HERE = os.path.dirname(os.path.abspath(__file__))
SIZES = {"M": (1024, 768), "L": (3000, 2000)}
R = TiffImagePlugin.IFDRational


def photo(w, h, seed=7):
    """Photo-like texture: blurred noise at several scales per channel, plus fine grain."""
    random.seed(seed)
    channels = []
    for c in range(3):
        base = Image.new("L", (w, h), 128)
        for scale, weight in ((64, 0.55), (16, 0.3), (4, 0.15)):
            small = Image.effect_noise((max(2, w // scale), max(2, h // scale)), 64).resize((w, h), Image.BICUBIC)
            base = Image.blend(base, small, weight)
        grain = Image.effect_noise((w, h), 6 + 3 * c)
        channels.append(Image.blend(base, grain, 0.12))
    img = Image.merge("RGB", channels)
    grad = Image.linear_gradient("L").resize((w, h)).convert("RGB")
    return Image.blend(img, grad, 0.25)


def diagram(w, h, seed=3):
    random.seed(seed)
    img = Image.new("RGB", (w, h), (250, 250, 248))
    d = ImageDraw.Draw(img)
    palette = [(31, 119, 180), (255, 127, 14), (44, 160, 44), (214, 39, 40), (148, 103, 189), (140, 86, 75),
               (127, 127, 127), (23, 190, 207)]
    for i in range(40):
        x0, y0 = random.randrange(w), random.randrange(h)
        x1, y1 = x0 + random.randrange(w // 3), y0 + random.randrange(h // 3)
        d.rectangle([x0, y0, x1, y1], fill=palette[i % len(palette)])
    for y in range(0, h, max(8, h // 60)):
        d.line([(0, y), (w, y)], fill=(200, 200, 200), width=1)
    for i in range(300):
        x, y = random.randrange(w), random.randrange(h)
        d.text((x, y), "Revenue %d" % i, fill=(20, 20, 20))
    return img


def lineart(w, h, seed=5):
    random.seed(seed)
    img = Image.new("L", (w, h), 255)
    d = ImageDraw.Draw(img)
    for i in range(0, h, 22):
        x = 40
        while x < w - 60:
            word = random.randrange(20, 90)
            d.rectangle([x, i + 4, x + word, i + 14], fill=0)
            x += word + 12
    for i in range(30):
        x0, y0 = random.randrange(w), random.randrange(h)
        d.ellipse([x0, y0, x0 + random.randrange(20, w // 3), y0 + random.randrange(20, h // 3)], outline=0, width=3)
    return img.convert("1")


def camera_exif():
    exif = Image.Exif()
    exif[0x010F] = "Acme"
    exif[0x0110] = "TestCam 1000"
    exif[0x0112] = 1
    sub = exif.get_ifd(0x8769)
    sub[0x829D] = R(28, 10)
    sub[0x9003] = "2024:03:15 10:30:00"
    gps = exif.get_ifd(0x8825)
    gps[1], gps[2], gps[3], gps[4] = "N", (R(51, 1), R(30, 1), R(2664, 100)), "W", (R(0, 1), R(7, 1), R(3972, 100))
    return exif.tobytes()


def save(img, folder, name, fmt, **kw):
    path = os.path.join(folder, name)
    buf = io.BytesIO()
    img.save(buf, fmt, **kw)
    data = buf.getvalue()
    if name.endswith("_exiffirst.jpg"):
        length = int.from_bytes(data[4:6], "big")
        data = data[:2] + data[4 + length:]
    with open(path, "wb") as f:
        f.write(data)


def main():
    for size, (w, h) in SIZES.items():
        folder = os.path.join(HERE, "out", size)
        os.makedirs(folder, exist_ok=True)
        p = photo(w, h)
        alpha = Image.linear_gradient("L").rotate(90).resize((w, h))
        pa = p.copy()
        pa.putalpha(alpha)
        dg = diagram(w, h)
        la = lineart(w, h)
        p256 = p.quantize(256)
        dg16 = dg.quantize(16)

        save(p, folder, "photo_rgb.png", "PNG")
        save(pa, folder, "photo_rgba.png", "PNG")
        save(p.convert("L"), folder, "photo_grey.png", "PNG")
        save(p256, folder, "photo_palette256.png", "PNG")
        save(dg, folder, "diagram_rgb.png", "PNG")
        save(dg16, folder, "diagram_palette16.png", "PNG")
        save(la, folder, "lineart_1bit.png", "PNG")

        save(p256, folder, "photo_palette256.gif", "GIF")
        save(dg16, folder, "diagram_palette16.gif", "GIF")

        save(p, folder, "photo_rgb_lzw.tif", "TIFF", compression="tiff_lzw")
        save(p, folder, "photo_rgb_deflate.tif", "TIFF", compression="tiff_adobe_deflate")
        save(p, folder, "photo_rgb_raw.tif", "TIFF", compression="raw")
        save(dg, folder, "diagram_rgb_packbits.tif", "TIFF", compression="packbits")
        save(p.convert("CMYK"), folder, "photo_cmyk_lzw.tif", "TIFF", compression="tiff_lzw")
        save(la, folder, "lineart_g4.tif", "TIFF", compression="group4")

        save(p, folder, "photo_lossless.webp", "WEBP", lossless=True, quality=50, method=4)
        save(pa, folder, "photo_lossless_alpha.webp", "WEBP", lossless=True, quality=50, method=4)
        save(dg, folder, "diagram_lossless.webp", "WEBP", lossless=True, quality=80, method=4)
        save(p, folder, "photo_lossy_q80.webp", "WEBP", quality=80, method=4)
        save(pa, folder, "photo_lossy_alpha_q80.webp", "WEBP", quality=80, method=4)

        save(p, folder, "photo_rgb24.bmp", "BMP")
        save(pa, folder, "photo_rgba32.bmp", "BMP")
        save(p256, folder, "photo_palette256.bmp", "BMP")
        save(la, folder, "lineart_1bit.bmp", "BMP")

        save(p, folder, "photo_baseline.jpg", "JPEG", quality=88)
        save(p, folder, "photo_progressive.jpg", "JPEG", quality=88, progressive=True)
        save(p, folder, "photo_exiffirst.jpg", "JPEG", quality=88, exif=camera_exif())
        save(p, folder, "photo_baseline_444.jpg", "JPEG", quality=88, subsampling=0)
        save(p, folder, "photo_progressive_444.jpg", "JPEG", quality=88, subsampling=0, progressive=True)
        save(p.convert("L"), folder, "photo_grey.jpg", "JPEG", quality=88)
        save(p.convert("CMYK"), folder, "photo_cmyk.jpg", "JPEG", quality=88)
        print(size, "done:", len(os.listdir(folder)), "files")

    # A 12 megapixel phone photo held sideways, as phones store portrait shots: the pixels are
    # landscape and EXIF orientation 6 says to rotate them 90 degrees clockwise for display.
    folder = os.path.join(HERE, "out", "Phone")
    os.makedirs(folder, exist_ok=True)
    exif = Image.Exif()
    exif[0x010F] = "Acme"
    exif[0x0112] = 6
    save(photo(4032, 3024), folder, "phone_orient6.jpg", "JPEG", quality=88, exif=exif.tobytes())
    print("Phone done:", len(os.listdir(folder)), "files")


if __name__ == "__main__":
    main()
