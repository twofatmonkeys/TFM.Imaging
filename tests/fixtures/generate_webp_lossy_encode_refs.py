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

Sources with transparency ("alpha": true) are the same photo content under an alpha plane, RGBA
PNGs, encoded as Pillow does by default: exact off, so libwebp averages chroma weighted by alpha
and flattens fully transparent blocks before coding the frame, and alpha_filtering 1 (fast), so it
may filter the plane. The planes are chosen so that libwebp keeps each filter somewhere: none,
horizontal, vertical and gradient, compressed and raw ("alphaFilter", "alphaCompression", read from
the first byte of libwebp's ALPH chunk). Their references add:

  "alphaSize", "alphaSha256"  the ALPH chunk's payload, header byte included, unpadded. Integer
                              arithmetic throughout, so the C# test holds the encoder to this hash.
  "fileSize", "fileSha256"    Pillow's whole file. The C# test compares its own file with it, with
                              the 'VP8 ' size field made to count the pad byte as libwebp does,
                              whenever its frame is libwebp's (it reports whether it is).

and their "psnr" is over the RGB samples of the pixels that are not fully transparent, since the
colour under alpha 0 is not kept.
"""
import io
import math

import PIL
from PIL import Image, features

from common import alpha_ramp, lcg, photo_rgb, rgba_from_rgb, sha256, write_bytes, write_manifest

FOLDER = "webp-lossy-encode"
ENCODED_BY = f"Pillow {PIL.__version__}, libwebp {features.version('webp')}"
QUALITIES = (50, 75, 90)
SOURCES = [(64, 48, 21), (257, 129, 22), (1024, 768, 23)]
entries = []


def clamp(v):
    return max(0, min(255, int(v)))


def disc(w, h, inner, slope):
    """Opaque in the middle, fading to transparent corners."""
    return bytes(clamp(255 * (inner - slope * math.hypot(x - w / 2, y - h / 2) / (min(w, h) / 2)))
                 for y in range(h) for x in range(w))


def cutout(w, h):
    """Two levels: fully transparent rectangles covering whole 8x8 blocks, the rest opaque."""
    return bytes(0 if (x % 32 < 17 and y % 24 < 16) else 255 for y in range(h) for x in range(w))


def columns(w, h):
    """Every column its own level, the same down the image: the vertical filter predicts it."""
    levels = lcg(5)
    column = [next(levels) for _ in range(w)]
    return bytes(column[x] for y in range(h) for x in range(w))


def across(w, h):
    return bytes(x * 255 // (w - 1) for y in range(h) for x in range(w))


def noise(w, h):
    values = lcg(9)
    return bytes(next(values) for _ in range(w * h))


# (name, width, height, seed, alpha plane)
ALPHA_SOURCES = [
    ("ramp", 64, 48, 31, alpha_ramp),
    ("disc", 97, 61, 32, lambda w, h: disc(w, h, 1.35, 1.7)),
    ("blob", 33, 31, 33, lambda w, h: disc(w, h, 1.3, 1.6)),
    ("cutout", 120, 88, 34, cutout),
    ("columns", 80, 56, 35, columns),
    ("across", 100, 75, 36, across),
    ("noise", 40, 30, 37, noise),
]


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

for name, width, height, seed, plane in ALPHA_SOURCES:
    alpha = plane(width, height)
    rgba = rgba_from_rgb(photo_rgb(width, height, seed=seed), alpha)
    image = Image.frombytes("RGBA", (width, height), rgba)
    source_file = f"source_alpha_{name}_{width}x{height}.png"
    write_bytes(FOLDER, source_file, png(image))
    visible = [i for i in range(width * height) if alpha[i] != 0]
    wanted = bytes(rgba[4 * i + c] for i in visible for c in range(3))
    by_method = {}
    for method in (4, 3):
        references = by_method[method] = []
        for quality in QUALITIES:
            buf = io.BytesIO()
            image.save(buf, "WEBP", quality=quality, method=method)
            webp = buf.getvalue()
            parts = chunks(webp)
            assert [p[0] for p in parts] == [b"VP8X", b"ALPH", b"VP8 "], [p[0] for p in parts]
            alph, vp8 = parts[1][1], parts[2][1]
            assert len(vp8) % 2 == 0, "libwebp counts the pad byte of an odd frame in the chunk size"
            decoded = Image.open(io.BytesIO(webp)).convert("RGBA").tobytes()
            assert decoded[3::4] == alpha
            got = bytes(decoded[4 * i + c] for i in visible for c in range(3))
            references.append({"quality": quality, "size": len(vp8), "psnr": psnr(wanted, got), "sha256": sha256(vp8),
                               "alphaSize": len(alph), "alphaSha256": sha256(alph),
                               "alphaFilter": alph[0] >> 2 & 3, "alphaCompression": alph[0] & 3,
                               "fileSize": len(webp), "fileSha256": sha256(webp)})
    entries.append({"file": source_file, "outcome": "decoded", "width": width, "height": height, "alpha": True,
                    "seed": seed, "references": by_method[4], "defaultReferences": by_method[3], "encodedBy": ENCODED_BY})

kept = {(r["alphaFilter"], r["alphaCompression"]) for e in entries if e.get("alpha")
        for r in e["references"] + e["defaultReferences"]}
assert {f for f, _ in kept} == {0, 1, 2, 3} and {c for _, c in kept} == {0, 1}, kept

write_manifest(FOLDER, entries)
print(len(entries), "sources,", ENCODED_BY)
for e in entries:
    extra = (lambda r: (r["alphaFilter"], r["alphaCompression"], r["alphaSize"])) if e.get("alpha") else (lambda r: ())
    print(e["file"], "method 4", [(r["quality"], r["size"], r["psnr"]) + extra(r) for r in e["references"]])
    print(e["file"], "method 3", [(r["quality"], r["size"], r["psnr"]) + extra(r) for r in e["defaultReferences"]])
