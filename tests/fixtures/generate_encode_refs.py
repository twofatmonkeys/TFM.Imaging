"""JPEG encoding references: Pillow's (libjpeg-turbo's) JPEG files for known sources, at qualities
30, 60, 85 and 95, at 4:2:0 and 4:4:4 for colour and as grey, with optimize=False (the standard
Huffman tables) and no metadata. The encoder follows libjpeg-turbo, so its output is compared with
these files byte for byte. Odd sizes exercise the edge padding and dummy blocks.

Sources are PNG. Each manifest entry: file (Pillow's JPEG), outcome "encoded", width, height,
source, quality, subsampling ("420", "444" or "grey"), and Pillow's file size and PSNR against
the source, the bounds a non-identical encoder would be held to."""
import io
import math
import PIL
from PIL import Image, features
from common import photo_rgb, sha256, write_bytes, write_manifest

FOLDER = "jpeg-encode"
ENCODED_BY = f"Pillow {PIL.__version__}, libjpeg-turbo {features.version('libjpeg_turbo')}"
entries = []


def png(image):
    buf = io.BytesIO()
    image.save(buf, "PNG")
    return buf.getvalue()


def psnr(a, b):
    mse = sum((x - y) ** 2 for x, y in zip(a, b)) / len(a)
    return 99.0 if mse == 0 else round(10 * math.log10(255 * 255 / mse), 3)


sources = {
    "rgb_64x48": Image.frombytes("RGB", (64, 48), photo_rgb(64, 48, seed=12)),
    "rgb_37x23": Image.frombytes("RGB", (37, 23), photo_rgb(37, 23, seed=13)),
    "rgb_1x1": Image.frombytes("RGB", (1, 1), bytes([200, 30, 90])),
    "grey_64x48": Image.frombytes("RGB", (64, 48), photo_rgb(64, 48, seed=14)).convert("L"),
    "grey_13x9": Image.frombytes("RGB", (13, 9), photo_rgb(13, 9, seed=15)).convert("L"),
}

for name, image in sources.items():
    source_file = f"source_{name}.png"
    write_bytes(FOLDER, source_file, png(image))
    entries.append({"file": source_file, "outcome": "decoded", "width": image.width, "height": image.height})
    modes = ["grey"] if image.mode == "L" else ["420", "444"]
    for mode in modes:
        for quality in (30, 60, 85, 95):
            kw = {} if mode == "grey" else {"subsampling": 2 if mode == "420" else 0}
            buf = io.BytesIO()
            image.save(buf, "JPEG", quality=quality, optimize=False, **kw)
            data = buf.getvalue()
            file = f"pillow_{name}_{mode}_q{quality}.jpg"
            write_bytes(FOLDER, file, data)
            decoded = Image.open(io.BytesIO(data)).convert(image.mode)
            entries.append({"file": file, "outcome": "encoded", "width": image.width, "height": image.height,
                            "source": source_file, "quality": quality, "subsampling": mode, "sha256": sha256(data),
                            "size": len(data), "psnr": psnr(image.tobytes(), decoded.tobytes()), "encodedBy": ENCODED_BY})

write_manifest(FOLDER, entries)
print(len(entries), "JPEG encoding references,", ENCODED_BY)
