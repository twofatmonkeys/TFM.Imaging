"""Checks that an independent decoder (Pillow) reads every file TFM.Imaging's encoders wrote, and,
for lossless output, that it decodes to exactly the pixels encoded.

Run by hand before committing encoder changes:

    $env:TFM_IMAGING_ENCODE_DUMP = "<empty folder>"
    dotnet test --filter "FullyQualifiedName~EncodeTests"
    python verify_encoded.py "<that folder>"

The tests write each encoded file beside "<name>.<layout>.<width>x<height>.raw", the pixels it
must decode to (Grey8, Rgb8 or Rgba8, packed rows)."""
import io
import os
import sys
from PIL import Image

MODES = {"Grey8": "L", "Rgb8": "RGB", "Rgba8": "RGBA"}


def main(folder):
    checked = failed = 0
    for raw in sorted(f for f in os.listdir(folder) if f.endswith(".raw")):
        name, layout, size, _ = raw.rsplit(".", 3)
        width, height = map(int, size.split("x"))
        with open(os.path.join(folder, name), "rb") as f:
            data = f.read()
        with open(os.path.join(folder, raw), "rb") as f:
            expected = f.read()
        try:
            image = Image.open(io.BytesIO(data))
            image.load()
            if image.size != (width, height):
                raise ValueError(f"size {image.size}, expected {(width, height)}")
            if image.convert(MODES[layout]).tobytes() != expected:
                raise ValueError("pixels differ")
        except Exception as e:  # any failure to read is a finding
            failed += 1
            print(f"FAIL {name}: {e}")
        checked += 1
    print(f"{checked} files checked, {failed} failed")
    return 1 if failed or not checked else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1]))
