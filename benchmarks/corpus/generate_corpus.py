"""Benchmark corpus: realistic sized images in every variant the decoders handle.

Generated on demand (it is large and gitignored):  python generate_corpus.py
Writes benchmarks/corpus/out/<size>/<name>.<ext>. Content is deterministic.

Four kinds of content, because they exercise decoders differently:
  photo   - smooth multi-scale texture with noise, standing in for a photograph
  diagram - flat colour regions and thin lines, like charts, logos and screenshots in documents
  lineart - black and white, like scanned or faxed pages
  real    - real photographs (REAL_PHOTOS), because noise does not compress or filter the way a
            camera's picture does. They are downloaded into benchmarks/corpus/cache (gitignored),
            never committed, and checked against a pinned SHA-256. Without a network the script
            says so and writes the rest of the corpus. Sources and licences: PHOTO-SOURCES.md.
"""
import hashlib
import http.client
import io
import os
import random
import sys
import urllib.request

from PIL import Image, ImageDraw, ImageFilter, ImageOps, TiffImagePlugin

HERE = os.path.dirname(os.path.abspath(__file__))
CACHE = os.path.join(HERE, "cache")
SIZES = {"M": (1024, 768), "L": (3000, 2000)}
PHONE_SIZE = (4032, 3024)
R = TiffImagePlugin.IFDRational
USER_AGENT = "benchmark-corpus-generator/1.0 (generate_corpus.py; python-urllib)"

# Real photographs, each dedicated to the public domain by its photographer under CC0 1.0 on
# Wikimedia Commons (own work, no attribution required). Keep PHOTO-SOURCES.md in step with this
# list. A new upload over a file on Commons changes its bytes, and the pinned hash then refuses it.
COMMONS = "https://commons.wikimedia.org/wiki/File:"
UPLOAD = "https://upload.wikimedia.org/wikipedia/commons/"
REAL_PHOTOS = [
    {   # Landscape with a sky gradient; a phone photo at exactly PHONE_SIZE.
        "name": "lake",
        "page": COMMONS + "Jenny_Lake_under_summer_clouds_from_the_hillside_above_its_west_shore,_Grand_Teton_National_Park.jpg",
        "url": UPLOAD + "3/3d/Jenny_Lake_under_summer_clouds_from_the_hillside_above_its_west_shore%2C_Grand_Teton_National_Park.jpg",
        "sha256": "b2f4845398783e8cdda53ce175470bff3c5666476150f591c57cbb62e73f459b",
    },
    {   # Dense foliage and dry grass: fine detail everywhere.
        "name": "foliage",
        "page": COMMONS + "Yellow_foliage_in_July,_La_P%C3%A2ture,_Ren%C3%A9dale,_2026.jpg",
        "url": UPLOAD + "4/48/Yellow_foliage_in_July%2C_La_P%C3%A2ture%2C_Ren%C3%A9dale%2C_2026.jpg",
        "sha256": "e209ff2a4dc5814728b227824acaa28558ed1e18fe31445303bc48d39ba808bb",
    },
    {   # Indoors, by window light, from a phone.
        "name": "room",
        "page": COMMONS + "Empty_Lecture_Room_Interior.jpg",
        "url": UPLOAD + "1/1e/Empty_Lecture_Room_Interior.jpg",
        "sha256": "3b646d241cc5a13fb334246628e7a8195a27a18ee5a2322aa8143fce816bd2b4",
    },
    {   # Hard edges: steel truss, rivets and deck grating against cloud.
        "name": "bridge",
        "page": COMMONS + "Columbia_River_seen_through_the_steel_truss,_Bridge_of_the_Gods.jpg",
        "url": UPLOAD + "8/88/Columbia_River_seen_through_the_steel_truss%2C_Bridge_of_the_Gods.jpg",
        "sha256": "9e817491b9af39335188498cbf2b7a8f8efb270beebe786d2afaab7797bae01a",
    },
]
PHONE_PHOTO = "lake"


class HashMismatch(Exception):
    pass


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


def sha256_of(path):
    digest = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def fetch(photo):
    """The cached source file of a real photo, downloaded on first use. Raises HashMismatch for a
    file that is not the pinned one, OSError or HTTPException when it cannot be downloaded."""
    path = os.path.join(CACHE, photo["name"] + ".jpg")
    if os.path.exists(path):
        actual = sha256_of(path)
        if actual != photo["sha256"]:
            raise HashMismatch("%s has SHA-256 %s, expected %s. Delete it to download it again."
                               % (path, actual, photo["sha256"]))
        return path

    os.makedirs(CACHE, exist_ok=True)
    part = path + ".part"
    request = urllib.request.Request(photo["url"], headers={"User-Agent": USER_AGENT})
    try:
        with urllib.request.urlopen(request, timeout=60) as response, open(part, "wb") as f:
            for block in iter(lambda: response.read(1 << 20), b""):
                f.write(block)
        actual = sha256_of(part)
        if actual != photo["sha256"]:
            raise HashMismatch("%s returned a file with SHA-256 %s, expected %s. The file on the "
                               "server has changed; it was not kept." % (photo["url"], actual, photo["sha256"]))
        os.replace(part, path)
    finally:
        if os.path.exists(part):
            os.remove(part)
    return path


def real_photo(source, w, h):
    """A real photo cut to the aspect ratio about its centre and reduced to the size, without the
    source's EXIF or colour profile, so every library decodes plain 8-bit RGB as it does for the
    generated content."""
    with Image.open(source) as img:
        fitted = ImageOps.fit(img.convert("RGB"), (w, h), Image.LANCZOS)
    fitted.info.clear()
    return fitted


def real_photos():
    """Writes the real photo files beside the generated ones. Returns False only when a file was
    refused for its hash; a failed download is reported and skipped."""
    ok = True
    for photo in REAL_PHOTOS:
        name = photo["name"]
        try:
            source = fetch(photo)
        except HashMismatch as e:
            print("REFUSED real photo '%s': %s" % (name, e))
            ok = False
            continue
        except (OSError, http.client.HTTPException) as e:
            print("SKIPPED real photo '%s': could not download %s (%s). Offline? The rest of the "
                  "corpus is complete; run again with a network for the real_%s files."
                  % (name, photo["url"], e, name))
            continue

        for size, (w, h) in SIZES.items():
            folder = os.path.join(HERE, "out", size)
            p = real_photo(source, w, h)
            save(p, folder, "real_%s.png" % name, "PNG")
            save(p, folder, "real_%s.jpg" % name, "JPEG", quality=88)
            save(p, folder, "real_%s_progressive.jpg" % name, "JPEG", quality=88, progressive=True)

        if name == PHONE_PHOTO:
            # Stored like phone_orient6.jpg. The source is already PHONE_SIZE, so these are the
            # camera's own pixels, not resampled ones.
            exif = Image.Exif()
            exif[0x010F] = "Acme"
            exif[0x0112] = 6
            save(real_photo(source, *PHONE_SIZE), os.path.join(HERE, "out", "Phone"), "real_%s_orient6.jpg" % name,
                 "JPEG", quality=88, exif=exif.tobytes())
        print("real photo '%s' done" % name)
    return ok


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
    save(photo(*PHONE_SIZE), folder, "phone_orient6.jpg", "JPEG", quality=88, exif=exif.tobytes())
    print("Phone done:", len(os.listdir(folder)), "files")

    # Last, so that nothing above depends on the network.
    return real_photos()


if __name__ == "__main__":
    sys.exit(0 if main() else 1)
