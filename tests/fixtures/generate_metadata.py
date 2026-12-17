"""Metadata fixtures: one small image carrying a rich EXIF block, in each container that holds one
(JPEG APP1, PNG eXIf, WebP EXIF), in both byte orders.

The EXIF block is laid out by the small TIFF writer below, not by Pillow, so the fixtures have
what Pillow does not write (an interoperability directory, a thumbnail directory with its JPEG,
both byte orders, undefined and signed rational values) and the expected values are the inputs
listed here, never the output of the code under test. Pillow carries the block into each
container unchanged and is used once more to cross-check that it reads the block back.

Each manifest entry: file, outcome, width, height, orientation, and "exif": the byte order, every
entry (directory, tag, name, type, count, then text, numbers, rationals or the SHA-256 of its
bytes, and the description a reader should give), the GPS summary, the three dates, the colour
space and the SHA-256 of the thumbnail.

ICC profiles come from icc_profiles.py, which writes each one by hand; see the section at the end."""
import io
import struct
from PIL import Image
import icc_profiles as icc
from common import photo_rgb, sha256, write_bytes, write_manifest

FOLDER = "metadata"
W, H = 8, 8

BYTE, ASCII, SHORT, LONG, RATIONAL, UNDEFINED, SRATIONAL = 1, 2, 3, 4, 5, 7, 10
TYPE_NAMES = {1: "Byte", 2: "Ascii", 3: "Short", 4: "Long", 5: "Rational", 7: "Undefined", 10: "SRational"}
SIZES = {1: 1, 2: 1, 3: 2, 4: 4, 5: 8, 7: 1, 10: 8}


def thumbnail_jpeg():
    buf = io.BytesIO()
    Image.frombytes("RGB", (4, 4), photo_rgb(4, 4, seed=5)).save(buf, "JPEG", quality=80)
    return buf.getvalue()


THUMBNAIL = thumbnail_jpeg()
MAKER_NOTE = bytes((i * 7 + 3) & 0xFF for i in range(40))

# (tag, name, type, value, description). Text is a str, bytes are bytes, numbers are a list of
# ints or of (numerator, denominator) pairs. A description of None means "the value as it is".
PRIMARY = [
    (0x010E, "ImageDescription", ASCII, "Harbour at dusk", None),
    (0x010F, "Make", ASCII, "Acme", None),
    (0x0110, "Model", ASCII, "TestCam 1000", None),
    (0x0112, "Orientation", SHORT, [6], "Rotate 90 CW"),
    (0x011A, "XResolution", RATIONAL, [(72, 1)], "72"),
    (0x011B, "YResolution", RATIONAL, [(72, 1)], "72"),
    (0x0128, "ResolutionUnit", SHORT, [2], "Inch"),
    (0x0131, "Software", ASCII, "FixtureGen 1.0", None),
    (0x0132, "DateTime", ASCII, "2024:03:10 08:15:00", None),
    (0x9C9B, "XPTitle", BYTE, "Hafen ü".encode("utf-16-le") + b"\0\0", "Hafen ü"),
]
EXIF = [
    (0x829A, "ExposureTime", RATIONAL, [(1, 250)], "1/250 sec"),
    (0x829D, "FNumber", RATIONAL, [(28, 10)], "f/2.8"),
    (0x8822, "ExposureProgram", SHORT, [3], "Aperture priority"),
    (0x8827, "ISOSpeedRatings", SHORT, [200], "200"),
    (0x9000, "ExifVersion", UNDEFINED, b"0232", "2.32"),
    (0x9003, "DateTimeOriginal", ASCII, "2024:03:09 17:45:30", None),
    (0x9004, "DateTimeDigitized", ASCII, "2024:03:09 17:45:31", None),
    (0x9010, "OffsetTime", ASCII, "+11:00", None),
    (0x9011, "OffsetTimeOriginal", ASCII, "+10:00", None),
    (0x9101, "ComponentsConfiguration", UNDEFINED, bytes([1, 2, 3, 0]), "YCbCr"),
    (0x9201, "ShutterSpeedValue", SRATIONAL, [(7965784, 1000000)], "1/250 sec"),
    (0x9202, "ApertureValue", RATIONAL, [(2970854, 1000000)], "f/2.8"),
    (0x9204, "ExposureBiasValue", SRATIONAL, [(-1, 3)], "-0.3333 EV"),
    (0x9207, "MeteringMode", SHORT, [5], "Pattern"),
    (0x9209, "Flash", SHORT, [0x19], "Flash fired, auto"),
    (0x920A, "FocalLength", RATIONAL, [(35, 1)], "35 mm"),
    (0x927C, "MakerNote", UNDEFINED, MAKER_NOTE, "(40 bytes)"),
    (0x9286, "UserComment", UNDEFINED, b"ASCII\0\0\0Test comment", "Test comment"),
    (0x9291, "SubsecTimeOriginal", ASCII, "25", None),
    (0xA001, "ColorSpace", SHORT, [0xFFFF], "Uncalibrated"),
    (0xA002, "PixelXDimension", LONG, [W], "8"),
    (0xA003, "PixelYDimension", LONG, [H], "8"),
    (0xA300, "FileSource", UNDEFINED, b"\x03", "Digital still camera"),
    (0xA301, "SceneType", UNDEFINED, b"\x01", "Directly photographed"),
    (0xA403, "WhiteBalance", SHORT, [0], "Auto white balance"),
    (0xA405, "FocalLengthIn35mmFilm", SHORT, [52], "52 mm"),
    (0xA432, "LensSpecification", RATIONAL, [(24, 1), (70, 1), (28, 10), (28, 10)], "24-70 mm f/2.8"),
    (0xA434, "LensModel", ASCII, "Acme 24-70", None),
]
GPS = [
    (0x0000, "GPSVersionID", BYTE, bytes([2, 3, 0, 0]), "2.3.0.0"),
    (0x0001, "GPSLatitudeRef", ASCII, "S", "South"),
    (0x0002, "GPSLatitude", RATIONAL, [(33, 1), (51, 1), (2536, 100)], "33° 51' 25.36\""),
    (0x0003, "GPSLongitudeRef", ASCII, "E", "East"),
    (0x0004, "GPSLongitude", RATIONAL, [(151, 1), (12, 1), (5400, 100)], "151° 12' 54\""),
    (0x0005, "GPSAltitudeRef", BYTE, bytes([1]), "Below sea level"),
    (0x0006, "GPSAltitude", RATIONAL, [(587, 10)], "58.7 m"),
    (0x0007, "GPSTimestamp", RATIONAL, [(7, 1), (45, 1), (305, 10)], "07:45:30.5 UTC"),
    (0x000C, "GPSSpeedRef", ASCII, "N", "Knots"),
    (0x000D, "GPSSpeed", RATIONAL, [(10, 1)], "10"),
    (0x0010, "GPSImgDirectionRef", ASCII, "T", "True north"),
    (0x0011, "GPSImgDirection", RATIONAL, [(2715, 10)], "271.5°"),
    (0x001B, "GPSProcessingMethod", UNDEFINED, b"ASCII\0\0\0GPS", "GPS"),
    (0x001D, "GPSDateStamp", ASCII, "2024:03:09", None),
    (0x001F, "GPSHPositioningError", RATIONAL, [(5, 1)], "5 m"),
]
INTEROP = [
    (0x0001, "InteroperabilityIndex", ASCII, "R03", "R03 (DCF option file, Adobe RGB)"),
    (0x0002, "InteroperabilityVersion", UNDEFINED, b"0100", "1.0"),
]
THUMB = [
    (0x0103, "Compression", SHORT, [6], "JPEG (old style)"),
    (0x011A, "XResolution", RATIONAL, [(96, 1)], "96"),
    (0x011B, "YResolution", RATIONAL, [(96, 1)], "96"),
    (0x0128, "ResolutionUnit", SHORT, [2], "Inch"),
]


def pack(order, typ, value):
    """The value's bytes as the block stores them, and its count."""
    if typ == ASCII:
        data = value.encode("latin-1") + b"\0"
        return data, len(data)
    if typ in (BYTE, UNDEFINED):
        return bytes(value), len(value)
    if typ == SHORT:
        return b"".join(struct.pack(order + "H", v) for v in value), len(value)
    if typ == LONG:
        return b"".join(struct.pack(order + "I", v) for v in value), len(value)
    if typ == RATIONAL:
        return b"".join(struct.pack(order + "II", n, d) for n, d in value), len(value)
    if typ == SRATIONAL:
        return b"".join(struct.pack(order + "ii", n, d) for n, d in value), len(value)
    raise ValueError(typ)


def directory_size(entries, order):
    size = 2 + 12 * len(entries) + 4
    for _, typ, value in entries:
        data, _ = pack(order, typ, value)
        if len(data) > 4:
            size += len(data) + (len(data) & 1)
    return size


def directory_bytes(entries, order, offset, next_offset):
    """One directory at a known offset: its entries in tag order, then the values that do not fit in four bytes."""
    entries = sorted(entries, key=lambda e: e[0])
    head = struct.pack(order + "H", len(entries))
    area = b""
    area_at = offset + 2 + 12 * len(entries) + 4
    for tag, typ, value in entries:
        data, count = pack(order, typ, value)
        head += struct.pack(order + "HHI", tag, typ, count)
        if len(data) <= 4:
            head += data.ljust(4, b"\0")
        else:
            head += struct.pack(order + "I", area_at + len(area))
            area += data + (b"\0" if len(data) & 1 else b"")
    return head + struct.pack(order + "I", next_offset) + area


def build_exif(order):
    """IFD0, the EXIF, interoperability and GPS directories, IFD1 and the thumbnail it points at."""
    bare = lambda entries: [(t, ty, v) for t, _, ty, v, _ in entries]
    pointer = lambda tag: (tag, LONG, [0])

    primary = bare(PRIMARY) + [pointer(0x8769), pointer(0x8825)]
    exif = bare(EXIF) + [pointer(0xA005)]
    thumb = bare(THUMB) + [(0x0201, LONG, [0]), (0x0202, LONG, [len(THUMBNAIL)])]

    at_primary = 8
    at_exif = at_primary + directory_size(primary, order)
    at_interop = at_exif + directory_size(exif, order)
    at_gps = at_interop + directory_size(bare(INTEROP), order)
    at_thumb = at_gps + directory_size(bare(GPS), order)
    at_jpeg = at_thumb + directory_size(thumb, order)

    primary = bare(PRIMARY) + [(0x8769, LONG, [at_exif]), (0x8825, LONG, [at_gps])]
    exif = bare(EXIF) + [(0xA005, LONG, [at_interop])]
    thumb = bare(THUMB) + [(0x0201, LONG, [at_jpeg]), (0x0202, LONG, [len(THUMBNAIL)])]

    header = (b"II" if order == "<" else b"MM") + struct.pack(order + "HI", 42, 8)
    block = header
    block += directory_bytes(primary, order, at_primary, at_thumb)
    block += directory_bytes(exif, order, at_exif, 0)
    block += directory_bytes(bare(INTEROP), order, at_interop, 0)
    block += directory_bytes(bare(GPS), order, at_gps, 0)
    block += directory_bytes(thumb, order, at_thumb, 0)
    assert len(block) == at_jpeg
    return block + THUMBNAIL, at_jpeg


def expected_entries(order, at_jpeg):
    """Every named entry a reader should report, the thumbnail's offset and length among them."""
    located = THUMB + [(0x0201, "JPEGInterchangeFormat", LONG, [at_jpeg], str(at_jpeg)),
                       (0x0202, "JPEGInterchangeFormatLength", LONG, [len(THUMBNAIL)], str(len(THUMBNAIL)))]
    out = []
    for directory, entries in (("Primary", PRIMARY), ("Exif", EXIF), ("Gps", GPS), ("Interop", INTEROP), ("Thumbnail", located)):
        for tag, name, typ, value, description in sorted(entries, key=lambda e: e[0]):
            data, count = pack(order, typ, value)
            entry = {"directory": directory, "tag": tag, "name": name, "type": TYPE_NAMES[typ], "count": count,
                     "bytesSha256": sha256(data)}
            if typ == ASCII:
                entry["text"] = value
                entry["description"] = description or value
            else:
                entry["description"] = description
            if typ in (RATIONAL, SRATIONAL):
                entry["rationals"] = [[n, d] for n, d in value]
                entry["numbers"] = [n / d for n, d in value]
            elif typ in (SHORT, LONG):
                entry["numbers"] = list(value)
            elif typ == BYTE:
                entry["numbers"] = list(value)
            out.append(entry)
    return out


EXPECTED_COMMON = {
    # 33 51' 25.36" S, 151 12' 54" E; altitude reference 1 is below sea level; 10 knots.
    "gps": {"latitude": -(33 + 51 / 60 + 25.36 / 3600), "longitude": 151 + 12 / 60 + 54 / 3600,
            "altitude": -58.7, "timestamp": "2024-03-09T07:45:30.5+00:00", "speed": 18.52,
            "imageDirection": 271.5, "horizontalError": 5.0},
    "dateTimeOriginal": "2024-03-09T17:45:30.25+10:00",
    # No OffsetTimeDigitized and no fraction in the block: the offset is zero, meaning unknown.
    "dateTimeDigitised": "2024-03-09T17:45:31+00:00",
    "dateTimeModified": "2024-03-10T08:15:00+11:00",
    # ColorSpace is uncalibrated and the interoperability index is R03.
    "colourSpace": "AdobeRgb",
    "thumbnailSha256": sha256(THUMBNAIL),
}

source = Image.frombytes("RGB", (W, H), photo_rgb(W, H, seed=33))
entries = []

for order, label in (("<", "le"), (">", "be")):
    block, at_jpeg = build_exif(order)
    expected = dict(EXPECTED_COMMON, byteOrder="II" if order == "<" else "MM", entries=expected_entries(order, at_jpeg))

    for fmt, ext, kw, outcome in (
        ("JPEG", "jpg", {"quality": 90}, "encoded"),
        ("PNG", "png", {}, "encoded"),
        ("WEBP", "webp", {"lossless": True, "exact": True}, "decoded"),
    ):
        name = f"exif_rich_{label}.{ext}"
        buf = io.BytesIO()
        # A JPEG APP1 segment starts with "Exif\0\0"; the PNG and WebP chunks hold the block alone.
        source.save(buf, fmt, exif=(b"Exif\0\0" + block) if fmt == "JPEG" else block, **kw)
        data = buf.getvalue()
        assert block in data, name

        # Pillow must read the block back: the fixture is a file other software understands.
        read = Image.open(io.BytesIO(data)).getexif()
        assert read[0x010F] == "Acme" and read[0x0112] == 6, name
        assert read.get_ifd(0x8769)[0x8827] == 200, name
        assert read.get_ifd(0x8825)[0x0001] == "S", name

        write_bytes(FOLDER, name, data)
        entries.append({"file": name, "outcome": outcome, "width": W, "height": H, "orientation": 6, "exif": expected})


# ---- ICC profiles -------------------------------------------------------------------------
# Each .icc entry: "outcome": "profile" and "profile": what the profile says about itself, all of
# it an input to icc_profiles.py. Each image entry with a profile: "icc", the profile's file
# name; the profile read from the image must be that file byte for byte.

CREATED = "2024-03-09T01:02:03"


def profile_entry(name, data, **said):
    write_bytes(FOLDER, name, data)
    entries.append({"file": name, "outcome": "profile", "profile": dict(said, size=len(data), created=CREATED)})
    return data


RGB_TAGS = ["desc", "cprt", "wtpt", "rXYZ", "gXYZ", "bXYZ", "rTRC", "gTRC", "bTRC"]

srgb = profile_entry(
    "srgb_v4.icc",
    icc.rgb_profile("sRGB", (4, 3, 0), icc.curve_srgb(),
                    icc.mluc([("fr", "FR", "sRVB de synthèse"), ("en", "US", "Synthetic sRGB")]),
                    icc.mluc([("en", "US", "No copyright")])),
    version="4.3.0", profileClass="Display", colourSpace="Rgb", connectionSpace="Xyz", components=3,
    intent="Perceptual", description="Synthetic sRGB", copyright="No copyright", wellKnown="Srgb", tags=RGB_TAGS)

profile_entry(
    "p3_v4.icc",
    icc.rgb_profile("Display P3", (4, 0, 0), icc.curve_srgb(), icc.mluc([("de", "DE", "Synthetisches P3")]),
                    icc.mluc([("en", "US", "No copyright")])),
    version="4.0.0", profileClass="Display", colourSpace="Rgb", connectionSpace="Xyz", components=3,
    intent="Perceptual", description="Synthetisches P3", copyright="No copyright", wellKnown="DisplayP3", tags=RGB_TAGS)

profile_entry(
    "adobe_v2.icc",
    icc.rgb_profile("Adobe RGB", (2, 1, 0), icc.curve_gamma(2.19921875), icc.desc_v2("Synthetic Adobe RGB"),
                    icc.text_tag("No copyright")),
    version="2.1.0", profileClass="Display", colourSpace="Rgb", connectionSpace="Xyz", components=3,
    intent="Perceptual", description="Synthetic Adobe RGB", copyright="No copyright", wellKnown="AdobeRgb", tags=RGB_TAGS)

profile_entry(
    "prophoto_v2.icc",
    icc.rgb_profile("ProPhoto RGB", (2, 4, 0), icc.curve_sampled(1.8), icc.desc_v2("Synthetic ProPhoto"),
                    icc.text_tag("No copyright")),
    version="2.4.0", profileClass="Display", colourSpace="Rgb", connectionSpace="Xyz", components=3,
    intent="Perceptual", description="Synthetic ProPhoto", copyright="No copyright", wellKnown="ProPhotoRgb", tags=RGB_TAGS)

profile_entry(
    "rec2020_v4.icc",
    icc.rgb_profile("Rec. 2020", (4, 4, 0), icc.curve_gamma(2.4), icc.mluc([("en", "US", "Synthetic Rec. 2020")]),
                    icc.mluc([("en", "US", "No copyright")])),
    version="4.4.0", profileClass="Display", colourSpace="Rgb", connectionSpace="Xyz", components=3,
    intent="Perceptual", description="Synthetic Rec. 2020", copyright="No copyright", wellKnown="Rec2020", tags=RGB_TAGS)

# sRGB's primaries with a straight-line curve: linear light, which is not sRGB.
profile_entry(
    "linear_srgb.icc",
    icc.rgb_profile("sRGB", (4, 3, 0), icc.curve_linear(), icc.mluc([("en", "US", "Linear sRGB primaries")]),
                    icc.mluc([("en", "US", "No copyright")])),
    version="4.3.0", profileClass="Display", colourSpace="Rgb", connectionSpace="Xyz", components=3,
    intent="Perceptual", description="Linear sRGB primaries", copyright="No copyright", wellKnown="None", tags=RGB_TAGS)

profile_entry(
    "grey_v2.icc",
    icc.profile((2, 1, 0), "mntr", "GRAY", "XYZ ",
                [("desc", icc.desc_v2("Synthetic grey")), ("wtpt", icc.xyz_tag(icc.D50)), ("kTRC", icc.curve_gamma(2.2))],
                intent=1),
    version="2.1.0", profileClass="Display", colourSpace="Grey", connectionSpace="Xyz", components=1,
    intent="RelativeColorimetric", description="Synthetic grey", copyright=None, wellKnown="None",
    tags=["desc", "wtpt", "kTRC"])

profile_entry(
    "cmyk_lab.icc",
    icc.profile((2, 1, 0), "prtr", "CMYK", "Lab ", [("desc", icc.desc_v2("Synthetic press"))], intent=3),
    version="2.1.0", profileClass="Output", colourSpace="Cmyk", connectionSpace="Lab", components=4,
    intent="AbsoluteColorimetric", description="Synthetic press", copyright=None, wellKnown="None", tags=["desc"])

# Larger than one JPEG segment holds (65,519 bytes), so a JPEG carries it in three.
big = profile_entry(
    "big_srgb.icc",
    icc.rgb_profile("sRGB", (4, 3, 0), icc.curve_srgb(), icc.mluc([("en", "US", "Big sRGB")]),
                    icc.mluc([("en", "US", "No copyright")]),
                    extra=[("zzzz", bytes((i * 31 + 7) & 0xFF for i in range(150_000)))]),
    version="4.3.0", profileClass="Display", colourSpace="Rgb", connectionSpace="Xyz", components=3,
    intent="Perceptual", description="Big sRGB", copyright="No copyright", wellKnown="Srgb", tags=RGB_TAGS + ["zzzz"])


def image_with(name, fmt, profile_name, profile_data, outcome, exif_block=None, **kw):
    buf = io.BytesIO()
    if exif_block is not None:
        kw["exif"] = exif_block
    source.save(buf, fmt, icc_profile=profile_data, **kw)
    data = buf.getvalue()
    assert Image.open(io.BytesIO(data)).info["icc_profile"] == profile_data, name
    write_bytes(FOLDER, name, data)
    entry = {"file": name, "outcome": outcome, "width": W, "height": H, "icc": profile_name}
    if exif_block is not None:
        entry["orientation"] = 6
    entries.append(entry)
    return data


image_with("icc_srgb.jpg", "JPEG", "srgb_v4.icc", srgb, "encoded", quality=90)
image_with("icc_srgb.png", "PNG", "srgb_v4.icc", srgb, "encoded")
image_with("icc_srgb.webp", "WEBP", "srgb_v4.icc", srgb, "decoded", lossless=True, exact=True)
image_with("icc_srgb.tif", "TIFF", "srgb_v4.icc", srgb, "decoded", compression="tiff_lzw")
big_jpeg = image_with("icc_big.jpg", "JPEG", "big_srgb.icc", big, "encoded", quality=90)
assert big_jpeg.count(b"ICC_PROFILE\0") == 3
image_with("icc_big.png", "PNG", "big_srgb.icc", big, "encoded")
image_with("icc_and_exif.jpg", "JPEG", "srgb_v4.icc", srgb, "encoded", exif_block=b"Exif\0\0" + build_exif("<")[0], quality=90)

write_manifest(FOLDER, entries)
print(len(entries), "metadata fixtures")
