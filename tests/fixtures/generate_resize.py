"""Resize fixtures: Pillow's Image.resize output for each filter and reduction, which the resampler
follows (Resample.c). Sources and results are PNG, which TFM.Imaging decodes losslessly.

Sources are grey, RGB and RGBA (photo-like, with an alpha ramp), at 64 x 48 for the ratios 0.9,
0.5 and 2.0 and at 240 x 160 for 0.1 and 0.013. Results use reducing_gap=None, so Pillow does the
plain convolution and no box pre-reduction. RGBA goes through Pillow's own premultiplication.

Each manifest entry: file, outcome "decoded", width, height, and for a result the source, the
filter and the ratio. Tests allow a difference of 1 per sample, 2 with alpha."""
import io
from PIL import Image
from common import alpha_ramp, photo_rgb, write_bytes, write_manifest

FOLDER = "resize"
FILTERS = {"box": Image.Resampling.BOX, "bilinear": Image.Resampling.BILINEAR,
           "bicubic": Image.Resampling.BICUBIC, "lanczos3": Image.Resampling.LANCZOS}
RATIOS = {"64x48": (0.9, 0.5, 2.0), "240x160": (0.1, 0.013)}
entries = []


def png(image):
    buf = io.BytesIO()
    image.save(buf, "PNG")
    return buf.getvalue()


def sources(w, h):
    rgb = Image.frombytes("RGB", (w, h), photo_rgb(w, h, seed=w))
    rgba = rgb.copy()
    rgba.putalpha(Image.frombytes("L", (w, h), alpha_ramp(w, h)))
    return {"grey": rgb.convert("L"), "rgb": rgb, "rgba": rgba}


for size, ratios in RATIOS.items():
    w, h = map(int, size.split("x"))
    for layout, image in sources(w, h).items():
        name = f"source_{layout}_{size}.png"
        write_bytes(FOLDER, name, png(image))
        entries.append({"file": name, "outcome": "decoded", "width": w, "height": h})
        for ratio in ratios:
            ow, oh = max(1, round(w * ratio)), max(1, round(h * ratio))
            for filter_name, method in FILTERS.items():
                out = image.resize((ow, oh), method, reducing_gap=None)
                result = f"expected/{layout}_{size}_{filter_name}_{ratio}.png"
                write_bytes(FOLDER, result, png(out))
                entries.append({"file": result, "outcome": "decoded", "width": ow, "height": oh,
                                "source": name, "filter": filter_name, "ratio": ratio})

write_manifest(FOLDER, entries)
print(len(entries), "resize fixtures")
