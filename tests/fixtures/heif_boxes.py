"""HEIF containers written box by box for the metadata fixtures (ISO/IEC 14496-12 boxes as
ISO/IEC 23008-12 uses them).

The files hold everything a reader of the container needs (the primary item, its size, turn,
mirror and colour profile, and EXIF and XMP items) and a few dummy bytes where the coded picture
would be: this library reads the container and never decodes the picture, and no encoder for
HEVC is at hand. What each file must report is the arguments it was built with."""
import struct


def box(kind, body):
    return struct.pack(">I", 8 + len(body)) + kind + body


def large_box(kind, body):
    """A box with a 64-bit size, as files over 4 GiB use and any box may."""
    return struct.pack(">I", 1) + kind + struct.pack(">Q", 16 + len(body)) + body


def full(kind, version, flags, body):
    return box(kind, bytes([version]) + flags.to_bytes(3, "big") + body)


def ftyp(major, compatible):
    return box(b"ftyp", major + struct.pack(">I", 0) + b"".join(compatible))


def infe(version, item_id, item_type, content_type=None):
    body = struct.pack(">H" if version == 2 else ">I", item_id) + struct.pack(">H", 0) + item_type + b"\0"
    if content_type is not None:
        body += content_type + b"\0"
    return full(b"infe", version, 0, body)


def iinf(entries, version=0):
    count = struct.pack(">H" if version == 0 else ">I", len(entries))
    return full(b"iinf", version, 0, count + b"".join(entries))


def ispe(width, height):
    return full(b"ispe", 0, 0, struct.pack(">II", width, height))


def irot(quarter_turns_anticlockwise):
    return box(b"irot", bytes([quarter_turns_anticlockwise]))


def imir(axis):
    """axis 0 exchanges top and bottom, axis 1 exchanges left and right."""
    return box(b"imir", bytes([axis]))


def colr_profile(profile, kind=b"prof"):
    return box(b"colr", kind + profile)


def colr_nclx():
    return box(b"colr", b"nclx" + struct.pack(">HHHB", 1, 13, 6, 0x80))


def ipma(item_id, indices, version=0, wide=False):
    body = struct.pack(">I", 1) + struct.pack(">H" if version == 0 else ">I", item_id) + bytes([len(indices)])
    for index in indices:
        body += struct.pack(">H", 0x8000 | index) if wide else bytes([0x80 | index])
    return full(b"ipma", version, 1 if wide else 0, body)


def iloc(items, version, offset_size=4, length_size=4, base_offset_size=0):
    """items: (item_id, construction_method, base_offset, [(offset, length), ...])."""
    def sized(value, size):
        return b"" if size == 0 else value.to_bytes(size, "big")

    body = bytes([offset_size << 4 | length_size, base_offset_size << 4])
    body += struct.pack(">H" if version < 2 else ">I", len(items))
    for item_id, method, base, extents in items:
        body += struct.pack(">H" if version < 2 else ">I", item_id)
        if version in (1, 2):
            body += struct.pack(">H", method)
        body += struct.pack(">H", 0) + sized(base, base_offset_size) + struct.pack(">H", len(extents))
        for offset, length in extents:
            body += sized(offset, offset_size) + sized(length, length_size)
    return full(b"iloc", version, 0, body)


def build(major, compatible, layout, large_mdat=False):
    """Assembles ftyp, meta and mdat. layout(media_offset) returns (meta children, media bytes,
    bytes to put before meta), where media_offset is where the media data starts in the file; it
    is called twice, since the offsets in iloc depend on the size of the boxes that hold them,
    which does not depend on the offsets."""
    head = ftyp(major, compatible)

    def assemble(media_offset):
        children, media, lead = layout(media_offset)
        meta = full(b"meta", 0, 0, b"".join(children))
        return head + lead + meta, media

    before, _ = assemble(0)
    front, media = assemble(len(before) + (16 if large_mdat else 8))
    assert len(front) == len(before)
    return front + (large_box if large_mdat else box)(b"mdat", media)
