"""Orientation fixtures: one small image stored in each of the eight EXIF orientations, in every
format that carries one (JPEG APP1, PNG eXIf, WebP EXIF, TIFF tag 274).

The expected upright pixels are the known source turned by Pillow's transpose for the orientation
(the table ImageOps.exif_transpose uses), and each file is cross-checked against Pillow: for PNG
and WebP, exif_transpose of Pillow's decode must match; for TIFF, Pillow 13 applies the tag itself
when it loads, so its decode must match directly. JPEG samples are not decoded yet, so JPEG
entries record only the orientation and size, as "encoded".

Each manifest entry: file, outcome, the stored width and height, the orientation, and for the
lossless formats the upright width, height and SHA-256 of the upright image as canonical RGBA."""
import io
from PIL import Image, ImageOps
from common import photo_rgb, sha256, write_bytes, write_manifest

FOLDER = "orientation"
W, H = 5, 3
source = Image.frombytes("RGB", (W, H), photo_rgb(W, H, seed=21))
entries = []

TRANSPOSE = {
    2: Image.Transpose.FLIP_LEFT_RIGHT,
    3: Image.Transpose.ROTATE_180,
    4: Image.Transpose.FLIP_TOP_BOTTOM,
    5: Image.Transpose.TRANSPOSE,
    6: Image.Transpose.ROTATE_270,
    7: Image.Transpose.TRANSVERSE,
    8: Image.Transpose.ROTATE_90,
}


def exif_for(orientation):
    exif = Image.Exif()
    exif[0x0112] = orientation
    return exif.tobytes()


def save(image, fmt, orientation, **kw):
    buf = io.BytesIO()
    if fmt == "TIFF":
        image.save(buf, fmt, tiffinfo={274: orientation}, **kw)
    else:
        image.save(buf, fmt, exif=exif_for(orientation), **kw)
    return buf.getvalue()


for orientation in range(1, 9):
    for fmt, ext, kw, lossless in (
        ("PNG", "png", {}, True),
        ("WEBP", "webp", {"lossless": True, "exact": True}, True),
        ("TIFF", "tif", {"compression": "tiff_lzw"}, True),
        ("JPEG", "jpg", {"quality": 95}, False),
    ):
        name = f"orientation{orientation}.{ext}"
        data = save(source, fmt, orientation, **kw)
        write_bytes(FOLDER, name, data)

        entry = {"file": name, "outcome": "decoded" if lossless else "encoded", "width": W, "height": H,
                 "orientation": orientation}
        if lossless:
            upright = source.transpose(TRANSPOSE[orientation]) if orientation > 1 else source
            decoded = Image.open(io.BytesIO(data))
            decoded.load()
            pillow_upright = decoded if fmt == "TIFF" else ImageOps.exif_transpose(decoded)
            assert pillow_upright.convert("RGB").tobytes() == upright.tobytes(), name
            entry.update({"uprightWidth": upright.width, "uprightHeight": upright.height,
                          "uprightRgbaSha256": sha256(upright.convert("RGBA").tobytes())})
        entries.append(entry)

write_manifest(FOLDER, entries)
print(len(entries), "orientation fixtures")
