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

ICC profiles come from icc_profiles.py and XMP packets from xmp_packets.py, each written by hand;
see the sections at the end."""
import io
import struct
from PIL import Image
import hashlib
import os
import zlib
import heif_boxes as hb
import icc_profiles as icc
import xmp_packets as xmp
from common import HERE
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


# ---- XMP ----------------------------------------------------------------------------------
# xmp_packets.py holds one model of properties and writes it in each spelling RDF/XML allows.
# Each .xmp entry: "outcome": "packet" and "xmp": every node a reader must report, in order
# (path, kind, value), and what the convenience members must give. Each image entry that carries
# a packet has the same "xmp", plus "xmpPacket", the file the stored packet must equal.

SUMMARY = {
    "title": "Harbour at dusk", "description": None, "creators": ["Ada Example", "Bob Sample"],
    "keywords": ["harbour", "dusk", "boats & <ships>"], "rights": "© 2024 Example",
    "createDate": "2024-03-09T17:45:30.25+10:00", "rating": 4, "creatorTool": "FixtureGen 1.0",
    # Asked for German, for English (only en-AU is there) and for French (falls back to the default).
    "localisedTitle": {"de": "Hafen bei Dämmerung", "en": "Harbour, late", "fr": "Harbour at dusk"},
}


def packet_entry(name, data, properties, summary=SUMMARY):
    write_bytes(FOLDER, name, data)
    expected = {"properties": properties, "summary": summary}
    entries.append({"file": name, "outcome": "packet", "xmp": expected})
    return expected


canonical_text, canonical_nodes = xmp.canonical()
compact_text, compact_nodes = xmp.compact()
canonical_bytes = canonical_text.encode("utf-8")
want_canonical = packet_entry("xmp_canonical.xmp", canonical_bytes, canonical_nodes)
packet_entry("xmp_compact.xmp", compact_text.encode("utf-8"), compact_nodes)
packet_entry("xmp_utf16.xmp", b"\xff\xfe" + canonical_text.encode("utf-16-le"), canonical_nodes)
packet_entry("xmp_utf16be_no_bom.xmp", xmp.canonical(wrapper=False)[0].encode("utf-16-be"), canonical_nodes)


def xmp_image(name, data, outcome, expected=want_canonical, packet_file="xmp_canonical.xmp"):
    write_bytes(FOLDER, name, data)
    entries.append({"file": name, "outcome": outcome, "width": W, "height": H, "xmp": expected, "xmpPacket": packet_file})


def saved(fmt, **kw):
    buf = io.BytesIO()
    source.save(buf, fmt, **kw)
    return buf.getvalue()


def png_chunk(kind, payload):
    return struct.pack(">I", len(payload)) + kind + payload + struct.pack(">I", zlib.crc32(kind + payload))


def png_with_itxt(compressed):
    """A PNG with the packet in an iTXt chunk before IDAT, stored plain or as a zlib stream."""
    png = saved("PNG")
    text = zlib.compress(canonical_bytes) if compressed else canonical_bytes
    payload = b"XML:com.adobe.xmp\0" + bytes([1 if compressed else 0, 0]) + b"\0" + b"\0" + text
    at = png.index(b"IDAT") - 4
    return png[:at] + png_chunk(b"iTXt", payload) + png[at:]


jpeg = saved("JPEG", quality=90, xmp=canonical_bytes)
assert b"http://ns.adobe.com/xap/1.0/\0" + canonical_bytes in jpeg
xmp_image("xmp.jpg", jpeg, "encoded")
xmp_image("xmp.png", png_with_itxt(False), "encoded")
xmp_image("xmp_compressed.png", png_with_itxt(True), "encoded")
webp = saved("WEBP", lossless=True, exact=True, xmp=canonical_bytes)
assert canonical_bytes in webp
xmp_image("xmp.webp", webp, "decoded")
tiff = saved("TIFF", compression="tiff_lzw", tiffinfo={700: canonical_bytes})
assert canonical_bytes in tiff
xmp_image("xmp.tif", tiff, "decoded")
for name in ("xmp.png", "xmp_compressed.png"):
    with open(os.path.join(HERE, FOLDER, name), "rb") as f:
        assert Image.open(f).info["XML:com.adobe.xmp"] == canonical_text, name

# GIF: an application extension "XMP Data" + "XMP", the packet as it is, then the magic trailer
# that lets a reader which skips sub-blocks find its way out (XMP specification Part 3).
gif = saved("GIF")
assert gif[-1:] == b";"
magic = bytes([1]) + bytes(range(255, -1, -1)) + bytes([0])
assert len(magic) == 258
xmp_image("xmp.gif", gif[:-1] + b"\x21\xff\x0bXMP DataXMP" + canonical_bytes + magic + b";", "decoded")

# Extended XMP: a packet too large for one JPEG segment. The main packet keeps some properties
# and names the rest's GUID (the MD5 of the extended packet); the rest is stored without an
# xpacket wrapper in as many segments as it takes, each saying where it goes. Stored here out of
# order, with a part of some other, stale packet beside them, which must be ignored.
big = {"q": "test:Big", "kind": "Seq", "items": [xmp.li(f"item {i} " + "x" * 60) for i in range(1500)]}
extended_text, extended_nodes = xmp.canonical([big] + xmp.MODEL[4:], wrapper=False)
extended_bytes = extended_text.encode("utf-8")
guid = hashlib.md5(extended_bytes).hexdigest().upper()
main_model = xmp.MODEL[:4] + [{"q": "xmpNote:HasExtendedXMP", "value": guid}]
main_text, _ = xmp.canonical(main_model)
main_bytes = main_text.encode("utf-8")


def app1(payload):
    assert len(payload) + 2 <= 0xFFFF
    return b"\xff\xe1" + struct.pack(">H", len(payload) + 2) + payload


def extension_parts(data, packet_guid, size=60000):
    return [app1(b"http://ns.adobe.com/xmp/extension/\0" + packet_guid.encode("ascii") + struct.pack(">II", len(data), at)
                 + data[at:at + size]) for at in range(0, len(data), size)]


stale_bytes = xmp.canonical([{"q": "test:Stale", "value": "must not be read"}], wrapper=False)[0].encode("utf-8")
parts = extension_parts(extended_bytes, guid)
assert len(parts) == 3
plain_jpeg = saved("JPEG", quality=90)
after_app0 = 4 + struct.unpack(">H", plain_jpeg[4:6])[0]
segments = parts[2] + extension_parts(stale_bytes, "0" * 32)[0] + parts[0] + app1(b"http://ns.adobe.com/xap/1.0/\0" + main_bytes) + parts[1]
write_bytes(FOLDER, "xmp_extended_main.xmp", main_bytes)
entries.append({"file": "xmp_extended_main.xmp", "outcome": "packet",
                "xmp": {"properties": xmp.flatten(main_model), "summary": dict(SUMMARY, createDate=None, rating=None, creatorTool=None)}})
xmp_image("xmp_extended.jpg", plain_jpeg[:after_app0] + segments + plain_jpeg[after_app0:], "encoded",
          expected={"properties": xmp.flatten(xmp.MODEL[:4]) + extended_nodes, "summary": SUMMARY},
          packet_file="xmp_extended_main.xmp")


# ---- IPTC ---------------------------------------------------------------------------------
# IIM datasets laid out by hand (IPTC IIM 4.2 chapter 1.5: a 0x1C marker, record, dataset, a two
# byte length, or an extended length when the value is 32,768 bytes or more). Each .iim entry:
# "outcome": "iptc" and "iptc": every dataset a reader must report (record, dataSet, name, text)
# and what the convenience members must give. Each image entry that carries datasets has the
# same "iptc", plus "iptcData", the file the stored datasets must equal.

NAMES = {(1, 0): "EnvelopeRecordVersion", (1, 90): "CodedCharacterSet", (2, 0): "ApplicationRecordVersion",
         (2, 5): "ObjectName", (2, 25): "Keywords", (2, 55): "DateCreated", (2, 60): "TimeCreated", (2, 80): "Byline",
         (2, 90): "City", (2, 101): "Country", (2, 105): "Headline", (2, 110): "Credit", (2, 116): "CopyrightNotice",
         (2, 120): "Caption", (2, 231): "2:231"}


def dataset(record, number, value):
    if len(value) < 0x8000:
        return bytes([0x1C, record, number]) + struct.pack(">H", len(value)) + value
    return bytes([0x1C, record, number]) + struct.pack(">HI", 0x8004, len(value)) + value


def iim(fields, encoding, declare_utf8):
    """fields: (record, dataset, text). Returns the block and the datasets a reader must report."""
    head = [(1, 0, struct.pack(">H", 4), "4")]
    if declare_utf8:
        head.append((1, 90, b"\x1b%G", "UTF-8"))
    head.append((2, 0, struct.pack(">H", 4), "4"))
    datasets = head + [(r, d, text.encode(encoding), text) for r, d, text in fields]
    block = b"".join(dataset(r, d, value) for r, d, value, _ in datasets)
    return block, [{"record": r, "dataSet": d, "name": NAMES[(r, d)], "text": text} for r, d, _, text in datasets]


def iptc_fields(caption):
    return [(2, 5, "Harbour"), (2, 25, "harbour"), (2, 25, "dusk"), (2, 25, "café"), (2, 55, "20240309"),
            (2, 60, "174530+1000"), (2, 80, "Ada Example"), (2, 80, "Bob Sample"), (2, 90, "Sydney"),
            (2, 101, "Australia"), (2, 105, "Evening on the water"), (2, 110, "Example Pictures"),
            (2, 116, "© 2024 Example"), (2, 120, caption), (2, 231, "private")]


def iptc_summary(caption):
    return {"objectName": "Harbour", "headline": "Evening on the water", "caption": caption,
            "keywords": ["harbour", "dusk", "café"], "bylines": ["Ada Example", "Bob Sample"],
            "copyrightNotice": "© 2024 Example", "credit": "Example Pictures", "city": "Sydney",
            "country": "Australia", "dateCreated": "2024-03-09T17:45:30+10:00"}


def iptc_entry(name, fields_caption, encoding, declare_utf8):
    block, datasets = iim(iptc_fields(fields_caption), encoding, declare_utf8)
    write_bytes(FOLDER, name, block)
    expected = {"datasets": datasets, "summary": iptc_summary(fields_caption)}
    entries.append({"file": name, "outcome": "iptc", "iptc": expected})
    return block, expected


CAPTION = "Boats at their moorings, late in the day – the cafés still open."
iptc_utf8, want_iptc = iptc_entry("iptc_utf8.iim", CAPTION, "utf-8", True)
# Nothing declared: UTF-8 is recognised because every value is valid UTF-8; Latin-1 is what is left.
iptc_entry("iptc_undeclared_utf8.iim", CAPTION, "utf-8", False)
iptc_entry("iptc_latin1.iim", CAPTION.replace("–", "-"), "latin-1", False)
# A caption of 70,000 bytes: an extended length, and more than one JPEG segment holds.
iptc_big, want_iptc_big = iptc_entry("iptc_big.iim", "Long caption. " * 5000, "utf-8", True)


def resource(identifier, data, name=b""):
    """A Photoshop image resource: "8BIM", id, a Pascal string name and the data, each padded to even."""
    pascal = bytes([len(name)]) + name
    pascal += b"\0" * (len(pascal) & 1)
    return b"8BIM" + struct.pack(">H", identifier) + pascal + struct.pack(">I", len(data)) + data + b"\0" * (len(data) & 1)


def resources_with(block):
    # A resolution resource before, an odd-length named one and a digest after: a reader has to walk them.
    return (resource(0x03ED, struct.pack(">IHHIHH", 72 << 16, 1, 1, 72 << 16, 1, 1)) + resource(0x0BB8, b"odd", name=b"nm")
            + resource(0x0404, block) + resource(0x0425, hashlib.md5(block).digest()))


def app13_segments(resources, size=65000):
    out = b""
    for at in range(0, len(resources), size):
        payload = b"Photoshop 3.0\0" + resources[at:at + size]
        out += b"\xff\xed" + struct.pack(">H", len(payload) + 2) + payload
    return out


def iptc_image(name, data, outcome, expected=want_iptc, data_file="iptc_utf8.iim"):
    write_bytes(FOLDER, name, data)
    entries.append({"file": name, "outcome": outcome, "width": W, "height": H, "iptc": expected, "iptcData": data_file})


iptc_image("iptc.jpg", plain_jpeg[:after_app0] + app13_segments(resources_with(iptc_utf8)) + plain_jpeg[after_app0:], "encoded")
big_segments = app13_segments(resources_with(iptc_big))
assert big_segments.count(b"Photoshop 3.0\0") == 2
iptc_image("iptc_big.jpg", plain_jpeg[:after_app0] + big_segments + plain_jpeg[after_app0:], "encoded",
           expected=want_iptc_big, data_file="iptc_big.iim")
assert Image.open(io.BytesIO(plain_jpeg[:after_app0] + app13_segments(resources_with(iptc_utf8)) + plain_jpeg[after_app0:])).info["photoshop"][0x0404] == iptc_utf8

def retyped_as_long(tiff, tag):
    """Rewrites one entry of a little-endian TIFF's first directory from bytes to 32-bit numbers,
    which libtiff will not write for this tag but files in circulation have."""
    assert tiff[:4] == b"II*\0"
    at = struct.unpack("<I", tiff[4:8])[0]
    for i in range(struct.unpack("<H", tiff[at:at + 2])[0]):
        entry = at + 2 + 12 * i
        number, kind, count = struct.unpack("<HHI", tiff[entry:entry + 8])
        if number == tag:
            assert kind in (1, 7) and count % 4 == 0 and count > 4
            return tiff[:entry + 2] + struct.pack("<HI", 4, count // 4) + tiff[entry + 8:]
    raise ValueError(tag)


# TIFF: the datasets under their own tag (33723), as bytes and, as many writers do, as 32-bit
# numbers padded to a multiple of four; and inside image resources (34377) with no tag of their own.
iptc_image("iptc.tif", saved("TIFF", compression="tiff_lzw", tiffinfo={33723: iptc_utf8}), "decoded")
padded = iptc_utf8 + b"\0" * (-len(iptc_utf8) % 4)
iptc_image("iptc_long.tif", retyped_as_long(saved("TIFF", compression="tiff_lzw", tiffinfo={33723: padded}), 33723), "decoded")
iptc_image("iptc_resources.tif", saved("TIFF", compression="tiff_lzw", tiffinfo={34377: resources_with(iptc_utf8)}), "decoded")


def raw_profile(data):
    """ImageMagick's text form of a profile: its name, its length, then hexadecimal, 36 bytes a line."""
    text = data.hex()
    lines = "\n".join(text[i:i + 72] for i in range(0, len(text), 72))
    return f"\niptc\n{len(data):8d}\n{lines}\n".encode("ascii")


def png_with_chunk(kind, payload):
    png = saved("PNG")
    at = png.index(b"IDAT") - 4
    return png[:at] + png_chunk(kind, payload) + png[at:]


app13_payload = b"Photoshop 3.0\0" + resources_with(iptc_utf8)
iptc_image("iptc_raw_profile.png", png_with_chunk(b"zTXt", b"Raw profile type iptc\0\0" + zlib.compress(raw_profile(app13_payload))), "encoded")
iptc_image("iptc_raw_profile_text.png", png_with_chunk(b"tEXt", b"Raw profile type iptc\0" + raw_profile(iptc_utf8)), "encoded")


# ---- HEIF containers ----------------------------------------------------------------------
# heif_boxes.py writes HEIC and AVIF containers box by box. Each entry: "outcome": "container",
# the stored width and height, the orientation the container's own turn and mirror properties
# amount to, and whichever of "exifMake", "icc" and "xmp"/"xmpPacket" the file carries.

EXIF_TRANSPOSE = {
    2: Image.Transpose.FLIP_LEFT_RIGHT, 3: Image.Transpose.ROTATE_180, 4: Image.Transpose.FLIP_TOP_BOTTOM,
    5: Image.Transpose.TRANSPOSE, 6: Image.Transpose.ROTATE_270, 7: Image.Transpose.TRANSVERSE, 8: Image.Transpose.ROTATE_90,
}


def orientation_of(operations):
    """The EXIF orientation that shows an image as these irot and imir properties, applied in order,
    do: found by doing both to a small picture with Pillow and seeing which orientation matches."""
    probe = Image.frombytes("RGB", (3, 2), photo_rgb(3, 2, seed=9))
    shown = probe
    for kind, value in operations:
        if kind == "irot":
            for _ in range(value):
                shown = shown.transpose(Image.Transpose.ROTATE_90)  # Pillow's ROTATE_90 is anticlockwise
        else:
            shown = shown.transpose(Image.Transpose.FLIP_TOP_BOTTOM if value == 0 else Image.Transpose.FLIP_LEFT_RIGHT)
    matches = [n for n in range(1, 9)
               if (probe if n == 1 else probe.transpose(EXIF_TRANSPOSE[n])).tobytes() == shown.tobytes()
               and (probe if n == 1 else probe.transpose(EXIF_TRANSPOSE[n])).size == shown.size]
    assert len(matches) == 1, operations
    return matches[0]


PICTURE = b"where the coded picture would be"
HDLR = hb.full(b"hdlr", 0, 0, struct.pack(">I", 0) + b"pict" + b"\0" * 13)
HVCC = hb.box(b"hvcC", b"\x01" + b"\0" * 22)
exif_le = build_exif("<")[0]
EXIF_ITEM = struct.pack(">I", 6) + b"Exif\0\0" + exif_le
RDF = b"application/rdf+xml"


def container_entry(name, data, width, height, operations, **carried):
    write_bytes(FOLDER, name, data)
    entries.append(dict({"file": name, "outcome": "container", "width": width, "height": height,
                         "orientation": orientation_of(operations)}, **carried))


# Everything in the media data, located by file offsets; a quarter turn anticlockwise.
def basic(media):
    at_exif = media + len(PICTURE)
    at_xmp = at_exif + len(EXIF_ITEM)
    children = [
        HDLR,
        hb.full(b"pitm", 0, 0, struct.pack(">H", 1)),
        hb.iinf([hb.infe(2, 1, b"hvc1"), hb.infe(2, 2, b"Exif"), hb.infe(2, 3, b"mime", RDF)]),
        hb.iloc([(1, 0, 0, [(media, len(PICTURE))]), (2, 0, 0, [(at_exif, len(EXIF_ITEM))]),
                 (3, 0, 0, [(at_xmp, len(canonical_bytes))])], version=0),
        hb.box(b"iprp", hb.box(b"ipco", HVCC + hb.ispe(40, 30) + hb.colr_profile(srgb) + hb.irot(1))
               + hb.ipma(1, [1, 2, 3, 4])),
    ]
    return children, PICTURE + EXIF_ITEM + canonical_bytes, b""


container_entry("heic_basic.heic", hb.build(b"heic", [b"mif1", b"heic"], basic), 40, 30, [("irot", 1)],
                exifMake="Acme", icc="srgb_v4.icc", xmp=want_canonical, xmpPacket="xmp_canonical.xmp")


# The XMP in the idat box with a length of zero ("to the end"), the EXIF in two extents either
# side of the picture with a base offset, wide property indices, a restricted profile, and a
# mirror followed by three quarter turns.
def scattered(media):
    half = len(EXIF_ITEM) // 2
    children = [
        HDLR,
        hb.full(b"pitm", 0, 0, struct.pack(">H", 1)),
        hb.iinf([hb.infe(2, 3, b"mime", RDF), hb.infe(2, 1, b"hvc1"), hb.infe(2, 2, b"Exif")]),
        hb.iloc([(1, 0, media, [(half, len(PICTURE))]),
                 (2, 0, media, [(0, half), (half + len(PICTURE), len(EXIF_ITEM) - half)]),
                 (3, 1, 0, [(0, 0)])], version=1, base_offset_size=4),
        hb.box(b"idat", canonical_bytes),
        hb.box(b"iprp", hb.box(b"ipco", HVCC + hb.imir(1) + hb.ispe(30, 40) + hb.irot(3) + hb.colr_profile(srgb, b"rICC"))
               + hb.ipma(1, [1, 3, 2, 4, 5], wide=True)),
    ]
    return children, EXIF_ITEM[:half] + PICTURE + EXIF_ITEM[half:], b""


container_entry("heic_scattered.heic", hb.build(b"mif1", [b"heic"], scattered), 30, 40, [("imir", 1), ("irot", 3)],
                exifMake="Acme", icc="srgb_v4.icc", xmp=want_canonical, xmpPacket="xmp_canonical.xmp")


# AVIF with 32-bit item numbers throughout, 64-bit offsets, a free box before meta, a 64-bit
# mdat size, colour given as code points (which is not a profile), and no EXIF.
def wide(media):
    children = [
        HDLR,
        hb.full(b"pitm", 1, 0, struct.pack(">I", 70000)),
        hb.iinf([hb.infe(3, 70000, b"av01"), hb.infe(3, 70001, b"mime", RDF)], version=1),
        hb.iloc([(70000, 0, 0, [(media, len(PICTURE))]), (70001, 0, 0, [(media + len(PICTURE), len(canonical_bytes))])],
                version=2, offset_size=8, length_size=8),
        hb.box(b"iprp", hb.box(b"ipco", hb.ispe(16, 9) + hb.colr_nclx()) + hb.ipma(70000, [1, 2], version=1)),
    ]
    return children, PICTURE + canonical_bytes, hb.box(b"free", b"\0" * 5)


container_entry("avif_wide.avif", hb.build(b"avif", [b"mif1", b"miaf"], wide, large_mdat=True), 16, 9, [],
                xmp=want_canonical, xmpPacket="xmp_canonical.xmp")

# A real AVIF, from libavif through Pillow, which turns the EXIF orientation it is given into
# irot and imir properties: the one fixture here that this folder's own writers did not lay out.
camera = Image.Exif()
camera[0x010F] = "Acme"
camera[0x0112] = 6
real = saved("AVIF", exif=camera.tobytes(), icc_profile=srgb, xmp=canonical_bytes, quality=60)
reopened = Image.open(io.BytesIO(real))
assert reopened.info["icc_profile"] == srgb and reopened.getexif()[0x010F] == "Acme"
write_bytes(FOLDER, "avif_pillow.avif", real)
entries.append({"file": "avif_pillow.avif", "outcome": "container", "width": W, "height": H, "orientation": 6,
                "exifMake": "Acme", "icc": "srgb_v4.icc", "xmp": want_canonical, "xmpPacket": "xmp_canonical.xmp"})

write_manifest(FOLDER, entries)
print(len(entries), "metadata fixtures")
