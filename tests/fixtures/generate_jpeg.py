"""JPEG fixtures. TFM.Imaging never decodes JPEG samples, so the manifest records what the header
reader must report: size, colour model, whether CMYK is stored inverted, resolution and EXIF."""
import io
from PIL import Image, TiffImagePlugin
from common import photo_rgb, write_bytes, write_manifest

W, H = 64, 48
FOLDER = "jpeg"
R = TiffImagePlugin.IFDRational


def encode(img, **kw):
    buf = io.BytesIO()
    img.save(buf, "JPEG", quality=90, **kw)
    return buf.getvalue()


def strip_app0(data):
    """Removes the JFIF APP0 segment so the file starts with APP1 Exif, as camera files do."""
    assert data[2:4] == b"\xff\xe0"
    length = int.from_bytes(data[4:6], "big")
    return data[:2] + data[4 + length:]


def replace_first(data, old, new):
    i = data.index(old)
    return data[:i] + new + data[i + len(old):]


def camera_exif():
    exif = Image.Exif()
    exif[0x010F] = "Acme"                 # Make
    exif[0x0110] = "TestCam 1000"         # Model
    exif[0x0112] = 1                      # Orientation
    exif[0x011A] = R(72, 1)               # XResolution
    exif[0x011B] = R(72, 1)               # YResolution
    exif[0x0128] = 2                      # ResolutionUnit: inch
    sub = exif.get_ifd(0x8769)
    sub[0x829D] = R(28, 10)               # FNumber 2.8
    sub[0x8827] = 400                     # ISOSpeedRatings
    sub[0x9003] = "2024:03:15 10:30:00"   # DateTimeOriginal
    gps = exif.get_ifd(0x8825)
    gps[0x0001] = "N"                                  # GPSLatitudeRef
    gps[0x0002] = (R(51, 1), R(30, 1), R(2664, 100))   # 51 30 26.64 = 51.5074
    gps[0x0003] = "W"                                  # GPSLongitudeRef
    gps[0x0004] = (R(0, 1), R(7, 1), R(3972, 100))     # 0 7 39.72 = 0.1277
    return exif.tobytes()


rgb = Image.frombytes("RGB", (W, H), photo_rgb(W, H))
entries = []


def add(name, data, **expect):
    write_bytes(FOLDER, name, data)
    entries.append({"file": name, **expect})


baseline = encode(rgb, dpi=(300, 300))
add("baseline_300dpi.jpg", baseline, outcome="encoded", width=W, height=H, colour="Rgb",
    invertedCmyk=False, resolution=[300, 300, "PixelsPerInch"])

add("progressive.jpg", encode(rgb, progressive=True, dpi=(96, 96)), outcome="encoded", width=W, height=H,
    colour="Rgb", invertedCmyk=False, resolution=[96, 96, "PixelsPerInch"])

add("grey.jpg", encode(rgb.convert("L"), dpi=(150, 150)), outcome="encoded", width=W, height=H, colour="Grey",
    invertedCmyk=False, resolution=[150, 150, "PixelsPerInch"])

add("cmyk_adobe.jpg", encode(rgb.convert("CMYK")), outcome="encoded", width=W, height=H, colour="Cmyk",
    invertedCmyk=True)

exif_bytes = camera_exif()
camera = strip_app0(encode(rgb, exif=exif_bytes))
add("exif_first_camera.jpg", camera, outcome="encoded", width=W, height=H, colour="Rgb", invertedCmyk=False,
    resolution=[72, 72, "PixelsPerInch"],
    exif={"Make": "Acme", "Model": "TestCam 1000", "Orientation": 1, "FNumber": 2.8,
          "DateTimeOriginal": "2024:03:15 10:30:00"},
    gps=[51.5074, -0.1277])

add("jfif_and_exif.jpg", encode(rgb, exif=exif_bytes, dpi=(300, 300)), outcome="encoded", width=W, height=H,
    colour="Rgb", invertedCmyk=False, resolution=[300, 300, "PixelsPerInch"], exif={"Make": "Acme"})

sof0 = b"\xff\xc0"
add("arithmetic_sof9.jpg", replace_first(baseline, sof0, b"\xff\xc9"), outcome="unsupported")
add("lossless_sof3.jpg", replace_first(baseline, sof0, b"\xff\xc3"), outcome="unsupported")
i = baseline.index(sof0)
add("twelve_bit.jpg", baseline[:i + 4] + b"\x0c" + baseline[i + 5:], outcome="unsupported")
add("truncated_header.jpg", baseline[:60], outcome="corrupt")
add("no_scan.jpg", baseline[:2] + baseline[2:20] + b"\xff\xd9", outcome="corrupt")

write_manifest(FOLDER, entries)
print(len(entries), "JPEG fixtures")
