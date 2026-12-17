"""Checks metadata this library wrote with other software.

Set TFM_IMAGING_METADATA_DUMP to an empty folder, run the tests (MetadataWriteTests and the
metadata encode and rewrite tests write what they produce there), then:

    python verify_metadata.py <folder>

Every file in the folder is checked by its extension:
  .exif   an EXIF block: Pillow must load it, follow its sub-directories and find its thumbnail
  .xmp    an XMP packet: Python's XML parser must accept it and find rdf:RDF in it
  .iim    IPTC datasets: walked here to the last byte, independently of the library
  images  Pillow must open them and decode their pixels; where a .json of the same name sits
          beside one, the EXIF, XMP, ICC and IPTC it lists must be what Pillow reads (IPTC in a
          PNG, which Pillow hands over as an undecoded text chunk, is decoded here)

Files named built.* were made by the builders from known values, which are checked too.
Exits 1 if anything fails."""
import io
import json
import os
import struct
import sys
import xml.etree.ElementTree as ET
from PIL import Image, IptcImagePlugin

RDF = "{http://www.w3.org/1999/02/22-rdf-syntax-ns#}"
DC = "{http://purl.org/dc/elements/1.1/}"
failures = []


def check(condition, name, message):
    if not condition:
        failures.append(f"{name}: {message}")


def load_exif(block):
    exif = Image.Exif()
    exif.load(b"Exif\0\0" + block)
    return exif


def verify_exif(name, block):
    exif = load_exif(block)
    sub = exif.get_ifd(0x8769)
    gps = exif.get_ifd(0x8825)

    # The thumbnail: IFD1 follows IFD0 and points at a JPEG inside the block.
    order = "<" if block[:2] == b"II" else ">"
    first = struct.unpack(order + "I", block[4:8])[0]
    count = struct.unpack(order + "H", block[first:first + 2])[0]
    next_ifd = struct.unpack(order + "I", block[first + 2 + 12 * count:first + 6 + 12 * count])[0]
    thumbnail = None
    if next_ifd:
        n = struct.unpack(order + "H", block[next_ifd:next_ifd + 2])[0]
        entries = {}
        for i in range(n):
            tag, _, _, value = struct.unpack(order + "HHII", block[next_ifd + 2 + 12 * i:next_ifd + 14 + 12 * i])
            entries[tag] = value
        check(0x0201 in entries and 0x0202 in entries, name, "the thumbnail directory does not locate a thumbnail")
        thumbnail = block[entries.get(0x0201, 0):entries.get(0x0201, 0) + entries.get(0x0202, 0)]
        check(thumbnail[:2] == b"\xff\xd8", name, "the thumbnail is not a JPEG")
        Image.open(io.BytesIO(thumbnail)).load()

    if name == "built.exif":
        check(exif[0x010F] == "Acme", name, f"Make is {exif.get(0x010F)!r}")
        check(exif[0x0112] == 6, name, f"Orientation is {exif.get(0x0112)!r}")
        check(abs(float(sub[0x829D]) - 2.8) < 1e-9, name, f"FNumber is {sub.get(0x829D)!r}")
        check(sub[0x9003] == "2024:03:09 17:45:30", name, f"DateTimeOriginal is {sub.get(0x9003)!r}")
        check(sub[0x9011] == "+10:00", name, f"OffsetTimeOriginal is {sub.get(0x9011)!r}")
        check(gps[1] == "S" and gps[3] == "E", name, "the GPS references are wrong")
        degrees = sum(float(v) / 60 ** i for i, v in enumerate(gps[2]))
        check(abs(degrees - 33.857044) < 1e-6, name, f"the latitude is {degrees}")
        check(thumbnail is not None, name, "there is no thumbnail")
    return len(exif) + len(sub) + len(gps)


def verify_xmp(name, packet):
    text = packet.decode("utf-8")
    root = ET.fromstring(text)
    rdf = root if root.tag == RDF + "RDF" else root.find(RDF + "RDF")
    check(rdf is not None, name, "no rdf:RDF element")
    if name == "built.xmp":
        title = rdf.find(f"{RDF}Description/{DC}title/{RDF}Alt/{RDF}li")
        check(title is not None and title.text == 'Harbour <at> dusk & "more"', name, "dc:title is wrong")
        check(title is not None and title.get("{http://www.w3.org/XML/1998/namespace}lang") == "x-default", name, "the first title is not the default")
        subjects = [li.text or "" for li in rdf.findall(f"{RDF}Description/{DC}subject/{RDF}Bag/{RDF}li")]
        check(subjects == ["harbour", "", "a\r\nb\tc"], name, f"dc:subject is {subjects!r}")
    return len(list(rdf.iter())) if rdf is not None else 0


def walk_iim(name, block):
    """Every dataset as (record, number, value), by the rules of IIM 4.2 section 1.5."""
    out, pos = [], 0
    while pos < len(block):
        check(block[pos] == 0x1C, name, f"byte {pos} is not a dataset marker")
        if block[pos] != 0x1C:
            break
        record, number, length = block[pos + 1], block[pos + 2], struct.unpack(">H", block[pos + 3:pos + 5])[0]
        pos += 5
        if length & 0x8000:
            width = length & 0x7FFF
            length = int.from_bytes(block[pos:pos + width], "big")
            pos += width
        out.append((record, number, block[pos:pos + length]))
        pos += length
    check(pos == len(block), name, "the datasets do not end where the block does")
    return out


def verify_iim(name, block):
    datasets = walk_iim(name, block)
    check((1, 90, b"\x1b%G") in datasets, name, "the block does not declare UTF-8")
    if name == "built.iim":
        texts = [(r, n, v.decode("utf-8")) for r, n, v in datasets if (r, n) not in ((1, 0), (1, 90), (2, 0), (2, 231))]
        check((2, 5, "Harbour – café") in texts, name, "the object name is wrong")
        check([t for r, n, t in texts if n == 25] == ["harbour", "dusk"], name, "the keywords are wrong")
        check(any(n == 120 and len(t) == 40000 for r, n, t in texts), name, "the long caption is wrong")
    return len(datasets)


def raw_profile_datasets(name, text):
    """The datasets in ImageMagick's text form of an IPTC profile, which is how a PNG carries one and
    which Pillow hands over undecoded: a name line, a length line, hexadecimal; inside, image
    resources, of which 0x0404 is the datasets."""
    lines = text.strip("\n").split("\n")
    check(lines[0].strip() == "iptc", name, f"the raw profile is named {lines[0]!r}")
    data = bytes.fromhex("".join(lines[2:]))
    check(len(data) == int(lines[1]), name, "the raw profile's length line is wrong")
    pos = 0
    while pos + 12 <= len(data):
        check(data[pos:pos + 4] == b"8BIM", name, "the raw profile does not hold image resources")
        identifier = struct.unpack(">H", data[pos + 4:pos + 6])[0]
        pos += 6 + ((1 + data[pos + 6] + 1) & ~1)
        length = struct.unpack(">I", data[pos:pos + 4])[0]
        if identifier == 0x0404:
            return walk_iim(name, data[pos + 4:pos + 4 + length])
        pos += 4 + length + (length & 1)
    check(False, name, "the raw profile has no IPTC resource")
    return []


def verify_image(name, data, folder):
    image = Image.open(io.BytesIO(data))
    image.load()
    described = os.path.join(folder, os.path.splitext(name)[0] + ".json")
    if not os.path.exists(described):
        return 0

    with open(described, encoding="utf-8") as f:
        want = json.load(f)
    checked = 0
    if "make" in want:
        exif = image.getexif()
        check(exif.get(0x010F) == want["make"], name, f"Make is {exif.get(0x010F)!r}, not {want['make']!r}")
        check(exif.get(0x0112, 1) == want.get("orientation", 1), name, f"Orientation is {exif.get(0x0112)!r}")
        if "latitudeRef" in want:
            check(exif.get_ifd(0x8825).get(1) == want["latitudeRef"], name, "the GPS latitude reference is wrong")
        if want.get("noGps"):
            check(not exif.get_ifd(0x8825), name, "there is a GPS directory")
        checked += 1
    elif want.get("noExif"):
        check(len(image.getexif()) == 0, name, "there is EXIF")
    if "iccSha256" in want:
        import hashlib
        profile = image.info.get("icc_profile")
        check(profile is not None and hashlib.sha256(profile).hexdigest() == want["iccSha256"], name, "the ICC profile is not the one written")
        checked += 1
    elif want.get("noIcc"):
        check(not image.info.get("icc_profile"), name, "there is an ICC profile")
    if "title" in want:
        packet = image.info.get("xmp") or image.info.get("XML:com.adobe.xmp")
        if isinstance(packet, str):
            packet = packet.encode("utf-8")
        check(packet is not None, name, "Pillow finds no XMP")
        if packet is not None:
            root = ET.fromstring(packet.decode("utf-8"))
            title = root.find(f".//{DC}title/{RDF}Alt/{RDF}li")
            check(title is not None and title.text == want["title"], name, "the XMP title is wrong")
        checked += 1
    elif want.get("noXmp"):
        check(not (image.info.get("xmp") or image.info.get("XML:com.adobe.xmp")), name, "there is XMP")
    if "objectName" in want:
        iptc = IptcImagePlugin.getiptcinfo(image) or {}
        value = iptc.get((2, 5))
        if value is None and "Raw profile type iptc" in image.info:
            value = dict(((r, n), v) for r, n, v in raw_profile_datasets(name, image.info["Raw profile type iptc"])).get((2, 5))
        check(value is not None and value.decode("utf-8") == want["objectName"], name, f"the IPTC object name is {value!r}")
        checked += 1
    if "width" in want:
        check(image.size == (want["width"], want["height"]), name, f"the size is {image.size}")
    return checked


def main(folder):
    counts = {}
    for name in sorted(os.listdir(folder)):
        path = os.path.join(folder, name)
        extension = os.path.splitext(name)[1].lower()
        if extension == ".json" or not os.path.isfile(path):
            continue
        with open(path, "rb") as f:
            data = f.read()
        try:
            if extension == ".exif":
                verify_exif(name, data)
            elif extension == ".xmp":
                verify_xmp(name, data)
            elif extension == ".iim":
                verify_iim(name, data)
            else:
                verify_image(name, data, folder)
        except Exception as error:  # anything another reader chokes on is a failure of the writer
            failures.append(f"{name}: {type(error).__name__}: {error}")
        counts[extension] = counts.get(extension, 0) + 1

    print(", ".join(f"{n} {e}" for e, n in sorted(counts.items())) or "nothing to check")
    for failure in failures:
        print("FAILED", failure)
    return 1 if failures or not counts else 0


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    sys.exit(main(sys.argv[1]))
