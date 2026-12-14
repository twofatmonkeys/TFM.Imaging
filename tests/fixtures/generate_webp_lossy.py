"""Lossy WebP (VP8) fixtures for the VP8 bitstream decoder.

Each fixture is a bare 'VP8 ' chunk payload (.vp8), the input Vp8Decoder takes, with the RGB that
libwebp decodes from it (through Pillow, which uses libwebp's default fancy upsampling) stored
gzipped under expected/. A lossy decoder's output can only come from a reference decoder, so this
is the one format where the expected pixels are another decoder's output on purpose: the goal is
to match libwebp exactly.

Pillow encodes with quality and method only. Header features its encoder never chooses (simple
loop filter, sharpness, loop filter deltas, segment data, quantiser deltas, several token
partitions) are produced by rewriting a Pillow encoded frame with vp8_syntax.py, and libwebp then
decodes the rewritten frame for the expected pixels. Each manifest entry records the features its
bitstream actually uses, parsed from the bitstream itself.

The crafted corrupt fixtures are checked to be rejected by libwebp too.
"""
import gzip
import io

from PIL import Image

import vp8_syntax
from common import lcg, photo_rgb, sha256, write_bytes, write_manifest

FOLDER = "webp-lossy"
entries = []


def encode(rgb, width, height, quality, method):
    img = Image.frombytes("RGB", (width, height), rgb)
    buf = io.BytesIO()
    img.save(buf, "WEBP", quality=quality, method=method)
    return buf.getvalue()


def vp8_payload(webp):
    """The payload of the 'VP8 ' chunk of a RIFF WebP file."""
    assert webp[:4] == b"RIFF" and webp[8:12] == b"WEBP"
    pos = 12
    while pos + 8 <= len(webp):
        fourcc = webp[pos:pos + 4]
        size = int.from_bytes(webp[pos + 4:pos + 8], "little")
        if fourcc == b"VP8 ":
            return webp[pos + 8:pos + 8 + size]
        pos += 8 + size + (size & 1)
    raise ValueError("no VP8 chunk")


def wrap(vp8):
    """A simple format WebP file around a VP8 payload."""
    chunk = b"VP8 " + len(vp8).to_bytes(4, "little") + vp8 + (b"\0" if len(vp8) & 1 else b"")
    return b"RIFF" + (4 + len(chunk)).to_bytes(4, "little") + b"WEBP" + chunk


def libwebp_rgb(vp8):
    img = Image.open(io.BytesIO(wrap(vp8)))
    img.load()
    return img.size, img.convert("RGB").tobytes()


def libwebp_rejects(vp8):
    try:
        libwebp_rgb(vp8)
    except Exception:  # Pillow raises OSError, ValueError or SyntaxError depending on where libwebp fails
        return True
    return False


def add(name, vp8, source):
    (width, height), rgb = libwebp_rgb(vp8)
    frame = vp8_syntax.parse(vp8)
    assert (frame.width, frame.height) == (width, height)
    write_bytes(FOLDER, name + ".vp8", vp8)
    write_bytes(FOLDER, f"expected/{name}.rgb.gz", gzip.compress(rgb, 9, mtime=0))
    entries.append({
        "file": name + ".vp8",
        "outcome": "decoded",
        "width": width,
        "height": height,
        "expected": f"expected/{name}.rgb.gz",
        "sha256": sha256(rgb),
        "source": source,
        "features": vp8_syntax.features(frame),
    })


def add_corrupt(name, vp8, outcome, source):
    assert libwebp_rejects(vp8), f"libwebp accepts {name}"
    write_bytes(FOLDER, name + ".vp8", vp8)
    entries.append({"file": name + ".vp8", "outcome": outcome, "source": source})


def rewrite(vp8, partitions=None, **changes):
    """Parses the frame, sets header fields and writes it again. List fields are replaced whole."""
    frame = vp8_syntax.parse(vp8)
    for key, value in changes.items():
        assert hasattr(frame.header, key), key
        setattr(frame.header, key, value)
    if partitions is not None:
        frame.header.log2_parts = {1: 0, 2: 1, 4: 2, 8: 3}[partitions]
    return vp8_syntax.write(frame)


# ---------------------------------------------------------------------------------- content

def flat_rgb(width, height):
    """Large flat areas and soft ramps, where 16x16 prediction wins and many blocks are skipped,
    with one small patch of detail."""
    noise = lcg(7)
    out = bytearray(width * height * 3)
    for y in range(height):
        for x in range(width):
            i = 3 * (y * width + x)
            if x < width // 2:
                r, g, b = 40, 90, 160
            elif y < height // 2:
                r, g, b = 230, 200, 40 + x * 100 // max(1, width)
            else:
                r, g, b = 250, 250, 250
            if width // 3 <= x < width // 3 + 12 and height // 3 <= y < height // 3 + 12:
                n = next(noise)
                r, g, b = n, 255 - n, (n * 3) & 0xFF
            out[i:i + 3] = bytes((r, g, b))
    return bytes(out)


def detail_rgb(width, height):
    """Fine directional texture in every quadrant (diagonals both ways, near vertical and near
    horizontal stripes), which drives the encoder to 4x4 prediction with every sub-block mode."""
    out = bytearray(width * height * 3)
    for y in range(height):
        for x in range(width):
            q = (2 if y >= height // 2 else 0) + (1 if x >= width // 2 else 0)
            if q == 0:
                v = ((x + y) // 2) % 2
            elif q == 1:
                v = ((x - y) // 3) % 2
            elif q == 2:
                v = ((x + 3 * y) // 4) % 2
            else:
                v = ((3 * x + y) // 4) % 2
            base = 40 + 170 * v
            out[3 * (y * width + x):3 * (y * width + x) + 3] = bytes((base, (base + x * 2) & 0xFF, 255 - base))
    return bytes(out)


CONTENT = {"photo": photo_rgb, "flat": flat_rgb, "detail": detail_rgb}


def pillow(kind, width, height, quality, method):
    rgb = CONTENT[kind](width, height)
    return vp8_payload(encode(rgb, width, height, quality, method))


if __name__ == "__main__":
    # ------------------------------------------------------------------------------ Pillow encodes

    base = {}
    for kind, w, h, q, m in [
        ("photo", 64, 48, 75, 4),
        ("photo", 64, 48, 5, 0),
        ("photo", 64, 48, 30, 2),
        ("photo", 64, 48, 95, 6),
        ("photo", 64, 48, 100, 5),
        ("photo", 64, 48, 75, 1),
        ("photo", 64, 48, 75, 3),
        ("detail", 96, 64, 75, 6),
        ("detail", 96, 64, 30, 3),
        ("detail", 96, 64, 95, 4),
        ("flat", 80, 48, 75, 4),
        ("flat", 80, 48, 100, 1),
        ("flat", 80, 48, 5, 6),
        ("flat", 160, 96, 30, 0),   # skipped 16x16 macroblocks
        ("flat", 96, 80, 90, 0),    # skipped B_PRED macroblocks
        ("photo", 1, 1, 75, 4),
        ("photo", 2, 2, 30, 4),
        ("photo", 3, 5, 95, 4),
        ("photo", 17, 9, 75, 4),
        ("detail", 33, 31, 75, 5),
        ("photo", 16, 16, 75, 4),
        ("photo", 255, 17, 75, 2),
        ("detail", 9, 130, 75, 1),
        ("photo", 128, 136, 75, 4),
    ]:
        name = f"{kind}_{w}x{h}_q{q}_m{m}"
        base[name] = pillow(kind, w, h, q, m)
        add(name, base[name], f"Pillow quality={q} method={m}")

    # The rewriter must reproduce a frame exactly before its changes can be trusted.
    for name, vp8 in base.items():
        assert libwebp_rgb(rewrite(vp8))[1] == libwebp_rgb(vp8)[1], f"rewriting {name} changed its pixels"

    # ------------------------------------------------------------------------------ header rewrites

    photo = base["photo_64x48_q75_m4"]
    detail = base["detail_96x64_q75_m6"]
    flat = base["flat_80x48_q75_m4"]
    tall = base["photo_128x136_q75_m4"]

    add("filter_simple_level20", rewrite(photo, simple=1, level=20, sharpness=0), "photo_64x48_q75_m4, simple filter")
    add("filter_simple_level40_sharp6", rewrite(detail, simple=1, level=40, sharpness=6), "detail_96x64_q75_m6, simple filter, sharpness 6")
    add("filter_simple_level63_sharp2", rewrite(flat, simple=1, level=63, sharpness=2), "flat_80x48_q75_m4, simple filter, sharpness 2")
    add("filter_normal_level50_sharp3", rewrite(photo, simple=0, level=50, sharpness=3), "photo_64x48_q75_m4, sharpness 3")
    add("filter_normal_level63_sharp7", rewrite(detail, simple=0, level=63, sharpness=7), "detail_96x64_q75_m6, sharpness 7")
    add("filter_normal_level10_sharp5", rewrite(base["detail_96x64_q30_m3"], simple=0, level=10, sharpness=5),
        "detail_96x64_q30_m3, low level (no high edge variance threshold)")
    add("filter_off", rewrite(base["photo_64x48_q30_m2"], level=0), "photo_64x48_q30_m2, loop filter off")
    add("filter_deltas_normal", rewrite(photo, use_lf_delta=1, update_lf_delta=1, ref_lf_delta=[6, -3, 0, 0], mode_lf_delta=[-12, 0, 5, 0]),
        "photo_64x48_q75_m4, loop filter deltas for intra and B_PRED")
    add("filter_deltas_simple_clamped", rewrite(detail, simple=1, level=60, use_lf_delta=1, update_lf_delta=1,
                                                ref_lf_delta=[20, 0, 0, 0], mode_lf_delta=[-63, 0, 0, 0]),
        "detail_96x64_q75_m6, simple filter, deltas pushing levels past 63 and below 0")
    add("segments_absolute", rewrite(photo, use_segment=1, update_map=1, update_data=1, absolute_delta=1,
                                     seg_quant=[10, 40, 80, 127], seg_filter=[0, 20, 40, 63]),
        "photo_64x48_q75_m4, absolute segment quantisers and filter levels")
    add("segments_delta", rewrite(detail, use_segment=1, update_map=1, update_data=1, absolute_delta=0,
                                  seg_quant=[-20, 5, 30, -60], seg_filter=[-10, 0, 15, 30]),
        "detail_96x64_q75_m6, segment quantiser and filter deltas")
    add("segments_off", rewrite(photo, use_segment=0), "photo_64x48_q75_m4, segmentation off")
    add("segments_map_probs", rewrite(flat, seg_probs=[30, 200, 128]), "flat_80x48_q75_m4, segment map with other tree probabilities")
    add("quant_deltas", rewrite(photo, dq=[7, -5, 8, -15, 15]), "photo_64x48_q75_m4, every quantiser delta set")
    add("quant_extremes", rewrite(base["photo_64x48_q5_m0"], use_segment=0, base_q=127, dq=[15, 15, -15, 15, -15]),
        "photo_64x48_q5_m0, quantiser index 127 with clipped deltas")
    add("quant_zero", rewrite(base["photo_64x48_q100_m5"], use_segment=0, base_q=0, dq=[-15, -15, -15, -15, -15]),
        "photo_64x48_q100_m5, quantiser index 0 with clipped deltas")
    add("partitions_2", rewrite(tall, partitions=2), "photo_128x136_q75_m4, 2 token partitions")
    add("partitions_4", rewrite(tall, partitions=4), "photo_128x136_q75_m4, 4 token partitions")
    add("partitions_8", rewrite(tall, partitions=8), "photo_128x136_q75_m4, 8 token partitions")
    add("partitions_8_two_rows", rewrite(base["photo_17x9_q75_m4"], partitions=8), "photo_17x9_q75_m4, 8 token partitions, most never used")
    add("skip_partitions_simple", rewrite(base["flat_96x80_q90_m0"], partitions=2, simple=1, level=30),
        "flat_96x80_q90_m0, skipped B_PRED macroblocks, simple filter, 2 partitions")
    add("combined_simple_segments_partitions", rewrite(tall, partitions=4, simple=1, level=32, sharpness=4, use_segment=1, update_map=1,
                                                       update_data=1, absolute_delta=0, seg_quant=[0, 10, -10, 20], seg_filter=[5, -5, 10, -20]),
        "photo_128x136_q75_m4, simple filter, segment deltas and 4 partitions together")

    # ------------------------------------------------------------------------------ corrupt and unsupported

    small = base["photo_17x9_q75_m4"]
    tag = small[0] | (small[1] << 8) | (small[2] << 16)
    first_len = tag >> 5

    def with_tag(vp8, new_tag):
        return new_tag.to_bytes(3, "little") + vp8[3:]

    def first_end(vp8):
        return 10 + ((vp8[0] | (vp8[1] << 8) | (vp8[2] << 16)) >> 5)

    # No empty payload: RobustnessTests cannot mutate a zero byte fixture. Vp8Tests covers it.
    add_corrupt("corrupt_truncated_header", small[:9], "corrupt", "frame header cut at 9 bytes")
    add_corrupt("corrupt_bad_start_code", small[:3] + b"\x9d\x01\x2b" + small[6:], "corrupt", "start code 9d 01 2b")
    add_corrupt("corrupt_zero_width", small[:6] + b"\x00\x00" + small[8:], "corrupt", "width 0")
    add_corrupt("corrupt_zero_height", small[:8] + b"\x00\x00" + small[10:], "corrupt", "height 0")
    add_corrupt("unsupported_inter_frame", with_tag(small, tag | 1), "unsupported", "frame tag marks an inter frame")
    add_corrupt("corrupt_not_shown", with_tag(small, tag & ~(1 << 4)), "corrupt", "frame tag show_frame bit clear")
    add_corrupt("corrupt_bad_profile", with_tag(small, (tag & ~(7 << 1)) | (5 << 1)), "corrupt", "profile 5")
    add_corrupt("corrupt_first_partition_too_long", with_tag(small, (tag & 0x1F) | ((len(small) - 10 + 1) << 5)), "corrupt",
                "first partition length past the end of the data")
    add_corrupt("corrupt_first_partition_truncated",
                with_tag(small, (tag & 0x1F) | ((first_len // 3) << 5))[:10 + first_len // 3] + small[10 + first_len:], "corrupt",
                "first partition cut to a third, token data kept")
    large = base["photo_64x48_q95_m6"]
    add_corrupt("corrupt_tokens_truncated", large[:len(large) * 2 // 3], "corrupt", "token partition cut at two thirds of the data")
    add_corrupt("corrupt_tokens_one_byte", large[:first_end(large) + 1], "corrupt", "token partition of a single byte")

    # Eight partitions declared, but too little data after partition 0 for their seven sizes.
    eight = rewrite(base["photo_1x1_q75_m4"], partitions=8)
    add_corrupt("corrupt_partition_sizes_truncated", eight[:first_end(eight) + 5], "corrupt", "8 partitions declared, 5 bytes of sizes")

    # Two partitions whose size table gives the first one everything, leaving the last empty.
    two = rewrite(small, partitions=2)
    two_tokens = len(two) - first_end(two) - 3
    add_corrupt("corrupt_last_partition_empty", two[:first_end(two)] + two_tokens.to_bytes(3, "little") + two[first_end(two) + 3:], "corrupt",
                "partition 0 size covers all token data, last partition empty")

    write_manifest(FOLDER, entries)
    print(f"{len(entries)} fixtures")
