"""Lossy WebP (VP8) encoding references: what libwebp (through Pillow) makes of known sources at
quality 50, 75 and 90 with method 4, libwebp's default and what HigherEffort asks for
("references"), and with method 3, the encoder's default effort ("defaultReferences"). Vp8Encoder
ports both.

Sources are photo-like (common.photo_rgb) PNGs at 64x48, 257x129 and 1024x768, committed so the C#
tests read the same pixels. Each source's manifest entry (outcome "decoded", width, height) lists
"references" and "defaultReferences": for each quality, the size of libwebp's VP8 payload and its
PSNR against the source.

"size" is the length of the 'VP8 ' chunk payload, the frame alone: the chunk size field of Pillow's
file, which counts the pad byte libwebp adds to an odd frame, so it can be one more than the frame.
The C# test compares the length of Vp8Encoder's frame (unpadded) with it. "psnr" is over all RGB
samples of libwebp's decoding (Pillow's) against the source, in dB. "sha256" is the hash of
libwebp's padded payload, recorded for reference only: the encoder's quantiser choice goes through a
double precision pow(), so its bytes are not tested for identity.

The encoder is held to PSNR >= reference - 0.5 dB and size <= reference + 15%.
"""
import io
import math

import PIL
from PIL import Image, features

from common import photo_rgb, sha256, write_bytes, write_manifest

FOLDER = "webp-lossy-encode"
ENCODED_BY = f"Pillow {PIL.__version__}, libwebp {features.version('webp')}"
QUALITIES = (50, 75, 90)
SOURCES = [(64, 48, 21), (257, 129, 22), (1024, 768, 23)]
entries = []


def png(image):
    buf = io.BytesIO()
    image.save(buf, "PNG", optimize=True)
    return buf.getvalue()


def chunks(webp):
    """The chunks of a RIFF WebP file as (fourcc, payload)."""
    assert webp[:4] == b"RIFF" and webp[8:12] == b"WEBP"
    assert int.from_bytes(webp[4:8], "little") + 8 == len(webp)
    pos = 12
    out = []
    while pos + 8 <= len(webp):
        fourcc = webp[pos:pos + 4]
        size = int.from_bytes(webp[pos + 4:pos + 8], "little")
        out.append((fourcc, webp[pos + 8:pos + 8 + size]))
        pos += 8 + size + (size & 1)
    assert pos == len(webp)
    return out


def psnr(a, b):
    sse = sum((x - y) ** 2 for x, y in zip(a, b))
    return 99.0 if sse == 0 else round(10 * math.log10(255 * 255 * len(a) / sse), 3)


for width, height, seed in SOURCES:
    rgb = photo_rgb(width, height, seed=seed)
    image = Image.frombytes("RGB", (width, height), rgb)
    source_file = f"source_photo_{width}x{height}.png"
    write_bytes(FOLDER, source_file, png(image))
    by_method = {}
    for method in (4, 3):
        references = by_method[method] = []
        for quality in QUALITIES:
            buf = io.BytesIO()
            image.save(buf, "WEBP", quality=quality, method=method)
            webp = buf.getvalue()
            # A simple format file: the RIFF header, then the 'VP8 ' chunk and nothing else.
            parts = chunks(webp)
            assert [p[0] for p in parts] == [b"VP8 "], [p[0] for p in parts]
            vp8 = parts[0][1]
            assert len(webp) == 20 + len(vp8)
            decoded = Image.open(io.BytesIO(webp)).convert("RGB").tobytes()
            references.append({"quality": quality, "size": len(vp8), "psnr": psnr(rgb, decoded), "sha256": sha256(vp8)})
    entries.append({"file": source_file, "outcome": "decoded", "width": width, "height": height,
                    "seed": seed, "references": by_method[4], "defaultReferences": by_method[3], "encodedBy": ENCODED_BY})

write_manifest(FOLDER, entries)
print(len(entries), "sources,", ENCODED_BY)
for e in entries:
    print(e["file"], "method 4", [(r["quality"], r["size"], r["psnr"]) for r in e["references"]])
    print(e["file"], "method 3", [(r["quality"], r["size"], r["psnr"]) for r in e["defaultReferences"]])
