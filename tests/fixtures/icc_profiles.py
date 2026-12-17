"""ICC profiles written by hand for the metadata fixtures (ICC.1:2022 section 7 and its tag types).

A profile here is its header, a tag table and the tags, nothing a colour engine would need
beyond that: the fixtures test reading what a profile says about itself. The colorants of each
RGB space are worked out from the published chromaticities of its primaries and white, adapted
to the D50 connection space with the linear Bradford transform, and checked against the values
real profiles of that space carry."""
import struct

D50 = (0.9642, 1.0, 0.8249)
D65_XY = (0.3127, 0.3290)
D50_XY = (0.3457, 0.3585)
BRADFORD = ((0.8951, 0.2664, -0.1614), (-0.7502, 1.7135, 0.0367), (0.0389, -0.0685, 1.0296))

# name: (red, green, blue, white) as xy chromaticities
SPACES = {
    "sRGB": ((0.64, 0.33), (0.30, 0.60), (0.15, 0.06), D65_XY),
    "Display P3": ((0.680, 0.320), (0.265, 0.690), (0.150, 0.060), D65_XY),
    "Adobe RGB": ((0.64, 0.33), (0.21, 0.71), (0.15, 0.06), D65_XY),
    "ProPhoto RGB": ((0.7347, 0.2653), (0.1596, 0.8404), (0.0366, 0.0001), D50_XY),
    "Rec. 2020": ((0.708, 0.292), (0.170, 0.797), (0.131, 0.046), D65_XY),
}

# What the red colorant of real profiles of each space reads, to four places, as a check on the maths.
PUBLISHED_RED = {
    "sRGB": (0.4360, 0.2225, 0.0139),
    "Display P3": (0.5151, 0.2412, -0.0011),
    "Adobe RGB": (0.6097, 0.3111, 0.0195),
}


def _mul(m, v):
    return tuple(sum(m[r][c] * v[c] for c in range(3)) for r in range(3))


def _inv(m):
    (a, b, c), (d, e, f), (g, h, i) = m
    det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g)
    return (((e * i - f * h) / det, (c * h - b * i) / det, (b * f - c * e) / det),
            ((f * g - d * i) / det, (a * i - c * g) / det, (c * d - a * f) / det),
            ((d * h - e * g) / det, (b * g - a * h) / det, (a * e - b * d) / det))


def _xyz(xy):
    x, y = xy
    return (x / y, 1.0, (1 - x - y) / y)


def colorants(name):
    """The red, green and blue primaries of a space as XYZ under D50."""
    red, green, blue, white = SPACES[name]
    prim = [_xyz(red), _xyz(green), _xyz(blue)]
    matrix = tuple(tuple(prim[c][r] for c in range(3)) for r in range(3))
    white_xyz = _xyz(white)
    scale = _mul(_inv(matrix), white_xyz)
    src = _mul(BRADFORD, white_xyz)
    dst = _mul(BRADFORD, D50)
    out = []
    for p in range(3):
        cone = _mul(BRADFORD, tuple(prim[p][i] * scale[p] for i in range(3)))
        out.append(_mul(_inv(BRADFORD), tuple(cone[i] * dst[i] / src[i] for i in range(3))))
    return out


for _name, _want in PUBLISHED_RED.items():
    _got = colorants(_name)[0]
    assert all(abs(g - w) < 0.0006 for g, w in zip(_got, _want)), (_name, _got)


def s15(value):
    return struct.pack(">i", round(value * 65536))


def xyz_tag(xyz):
    return b"XYZ \0\0\0\0" + b"".join(s15(v) for v in xyz)


def desc_v2(text):
    """textDescriptionType: counted ASCII, then an empty Unicode and an empty Macintosh form."""
    ascii_ = text.encode("ascii") + b"\0"
    return b"desc\0\0\0\0" + struct.pack(">I", len(ascii_)) + ascii_ + b"\0" * (4 + 4 + 2 + 1 + 67)


def text_tag(text):
    return b"text\0\0\0\0" + text.encode("ascii") + b"\0"


def mluc(records):
    """multiLocalizedUnicodeType from (language, country, text) records."""
    head = b"mluc\0\0\0\0" + struct.pack(">II", len(records), 12)
    at = len(head) + 12 * len(records)
    table, strings = b"", b""
    for language, country, text in records:
        data = text.encode("utf-16-be")
        table += language.encode("ascii") + country.encode("ascii") + struct.pack(">II", len(data), at + len(strings))
        strings += data
    return head + table + strings


def curve_gamma(gamma):
    return b"curv\0\0\0\0" + struct.pack(">IH", 1, round(gamma * 256))


def curve_linear():
    return b"curv\0\0\0\0" + struct.pack(">I", 0)


def curve_srgb():
    """parametricCurveType 3: the sRGB transfer function."""
    return b"para\0\0\0\0" + struct.pack(">HH", 3, 0) + b"".join(
        s15(v) for v in (2.4, 1 / 1.055, 0.055 / 1.055, 1 / 12.92, 0.04045))


def curve_sampled(gamma, count=256):
    return b"curv\0\0\0\0" + struct.pack(">I", count) + b"".join(
        struct.pack(">H", round(((i / (count - 1)) ** gamma) * 65535)) for i in range(count))


def profile(version, device_class, space, pcs, tags, intent=0, created=(2024, 3, 9, 1, 2, 3)):
    """A whole profile. version is (major, minor, bugfix); tags is a list of (signature, data)."""
    table = struct.pack(">I", len(tags))
    at = 128 + 4 + 12 * len(tags)
    body = b""
    for signature, data in tags:
        table += signature.encode("ascii") + struct.pack(">II", at + len(body), len(data))
        body += data + b"\0" * (-len(data) % 4)

    size = at + len(body)
    header = struct.pack(">I", size) + b"test"
    header += bytes([version[0], version[1] << 4 | version[2], 0, 0])
    header += device_class.encode("ascii") + space.encode("ascii") + pcs.encode("ascii")
    header += struct.pack(">6H", *created)
    header += b"acsp" + b"\0" * 4 + b"\0" * 4 + b"\0" * 4 + b"\0" * 4 + b"\0" * 8
    header += struct.pack(">I", intent)
    header += b"".join(s15(v) for v in D50)
    header += b"test" + b"\0" * 16 + b"\0" * 28
    assert len(header) == 128
    return header + table + body


def rgb_profile(space, version, curve, description, copyright_, extra=()):
    red, green, blue = colorants(space)
    tags = [("desc", description), ("cprt", copyright_), ("wtpt", xyz_tag(D50)),
            ("rXYZ", xyz_tag(red)), ("gXYZ", xyz_tag(green)), ("bXYZ", xyz_tag(blue)),
            ("rTRC", curve), ("gTRC", curve), ("bTRC", curve)]
    return profile(version, "mntr", "RGB ", "XYZ ", tags + list(extra))
