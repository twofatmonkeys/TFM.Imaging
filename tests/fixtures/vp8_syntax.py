"""A minimal VP8 key frame parser and writer, used by generate_webp_lossy.py.

Pillow exposes only quality and method for lossy WebP, so the encoder always picks the loop
filter type, sharpness, segment data and a single token partition. To cover the rest of the
bitstream, the generator parses a Pillow encoded frame with this module, changes header fields
(filter type and level, sharpness, loop filter deltas, segment and quantiser data, number of token
partitions) and writes the frame again. Every change keeps the stream valid, so libwebp, through
Pillow, decodes the result and provides the expected pixels.

The syntax functions take a coder that either reads (returns decoded values) or writes (encodes
the values given), so one description of the bitstream (RFC 6386 sections 9, 11 and 13, in
libwebp's parse order) serves both directions. Tokens are not modelled: each macroblock row's
token bits are recorded with their probabilities and replayed into whichever partition the row
belongs to, which is valid because token probabilities do not depend on the partition layout.
"""

# Mode numbers as in the bitstream (libwebp's enum).
B_DC, B_TM, B_VE, B_HE, B_RD, B_VR, B_LD, B_VL, B_HD, B_HU = range(10)
DC_PRED, TM_PRED, V_PRED, H_PRED = 0, 1, 2, 3

# Decision trees: (probability index, subtree for 0, subtree for 1); ints are leaves.
BMODE_TREE = (0, B_DC, (1, B_TM, (2, B_VE, (3, (4, B_HE, (5, B_RD, B_VR)), (6, B_LD, (7, B_VL, (8, B_HD, B_HU)))))))
YMODE_TREE = (0, (2, DC_PRED, V_PRED), (1, H_PRED, TM_PRED))
YMODE_PROBS = (156, 128, 163)
UVMODE_TREE = (0, DC_PRED, (1, V_PRED, (2, H_PRED, TM_PRED)))
UVMODE_PROBS = (142, 114, 183)
SEGMENT_TREE = (0, (1, 0, 1), (2, 2, 3))

BANDS = [0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7, 0]
CAT_PROBS = [[173, 148, 140], [176, 155, 140, 135], [180, 157, 141, 134, 130],
             [254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129]]


class BoolDecoder:
    """RFC 6386 section 7 boolean decoder. Reads zeros past the end and counts them."""

    def __init__(self, data):
        self.data = data
        self.pos = 0
        self.overrun = 0
        self.value = (self._byte() << 8) | self._byte()
        self.range = 255
        self.bit_count = 0

    def _byte(self):
        if self.pos < len(self.data):
            b = self.data[self.pos]
        else:
            b = 0
            self.overrun += 1
        self.pos += 1
        return b

    def decode(self, prob):
        split = 1 + (((self.range - 1) * prob) >> 8)
        big_split = split << 8
        if self.value >= big_split:
            bit = 1
            self.range -= split
            self.value -= big_split
        else:
            bit = 0
            self.range = split
        while self.range < 128:
            self.value <<= 1
            self.range <<= 1
            self.bit_count += 1
            if self.bit_count == 8:
                self.bit_count = 0
                self.value |= self._byte()
        return bit


class BoolEncoder:
    """libwebp's VP8BitWriter (src/utils/bit_writer_utils.c)."""

    def __init__(self):
        self.range = 254
        self.value = 0
        self.run = 0
        self.nb_bits = -8
        self.buf = bytearray()

    def _flush(self):
        s = 8 + self.nb_bits
        bits = self.value >> s
        self.value -= bits << s
        self.nb_bits -= 8
        if (bits & 0xFF) != 0xFF:
            if bits & 0x100 and self.buf:
                self.buf[-1] += 1
            if self.run:
                self.buf.extend([0x00 if bits & 0x100 else 0xFF] * self.run)
                self.run = 0
            self.buf.append(bits & 0xFF)
        else:
            self.run += 1

    def put(self, bit, prob):
        split = (self.range * prob) >> 8
        if bit:
            self.value += split + 1
            self.range -= split + 1
        else:
            self.range = split
        if self.range < 127:
            shift = 8 - (self.range + 1).bit_length()
            self.range = ((self.range + 1) << shift) - 1
            self.value <<= shift
            self.nb_bits += shift
            if self.nb_bits > 0:
                self._flush()

    def finish(self):
        for _ in range(9 - self.nb_bits):
            self.put(0, 128)
        self.nb_bits = 0
        self._flush()
        return bytes(self.buf)


class Reader:
    reading = True

    def __init__(self, decoder, log=None):
        self.d = decoder
        self.log = log

    def bit(self, prob, value=None):
        b = self.d.decode(prob)
        if self.log is not None:
            self.log.append((prob, b))
        return b

    def literal(self, n, value=None):
        v = 0
        for _ in range(n):
            v = (v << 1) | self.bit(128)
        return v

    def signed(self, n, value=None):
        v = self.literal(n)
        return -v if self.bit(128) else v


class Writer:
    reading = False

    def __init__(self):
        self.e = BoolEncoder()

    def bit(self, prob, value):
        self.e.put(int(bool(value)), prob)
        return int(bool(value))

    def literal(self, n, value):
        for i in reversed(range(n)):
            self.e.put((value >> i) & 1, 128)
        return value

    def signed(self, n, value):
        self.literal(n, abs(value))
        self.bit(128, value < 0)
        return value


def _contains(node, value):
    if isinstance(node, tuple):
        return _contains(node[1], value) or _contains(node[2], value)
    return node == value


def tree(c, node, probs, value=None):
    while isinstance(node, tuple):
        i, zero, one = node
        b = c.bit(probs[i], None if c.reading else _contains(one, value))
        node = one if b else zero
    return node


def optional_signed(c, n, value):
    """A flag, then a signed value if set; absent means 0."""
    if c.bit(128, None if c.reading else value != 0):
        return c.signed(n, value)
    return 0


class Header:
    """The frame header fields, in bitstream order. Lists hold per-segment or per-delta values."""

    def __init__(self):
        self.colorspace = self.clamp = 0
        self.use_segment = self.update_map = self.update_data = 0
        self.absolute_delta = 0
        self.seg_quant = [0] * 4
        self.seg_filter = [0] * 4
        self.seg_probs = [255] * 3
        self.simple = self.level = self.sharpness = 0
        self.use_lf_delta = self.update_lf_delta = 0
        self.ref_lf_delta = [0] * 4
        self.mode_lf_delta = [0] * 4
        self.log2_parts = 0
        self.base_q = 0
        self.dq = [0] * 5          # y1 dc, y2 dc, y2 ac, uv dc, uv ac
        self.refresh_entropy = 0
        self.coeff_probs = list(DEFAULT_COEFF_PROBS)
        self.use_skip = 0
        self.skip_prob = 0


def header_syntax(c, h):
    h.colorspace = c.bit(128, h.colorspace)
    h.clamp = c.bit(128, h.clamp)

    h.use_segment = c.bit(128, h.use_segment)
    if h.use_segment:
        h.update_map = c.bit(128, h.update_map)
        h.update_data = c.bit(128, h.update_data)
        if h.update_data:
            h.absolute_delta = c.bit(128, h.absolute_delta)
            for s in range(4):
                h.seg_quant[s] = optional_signed(c, 7, h.seg_quant[s])
            for s in range(4):
                h.seg_filter[s] = optional_signed(c, 6, h.seg_filter[s])
        if h.update_map:
            for s in range(3):
                if c.bit(128, None if c.reading else h.seg_probs[s] != 255):
                    h.seg_probs[s] = c.literal(8, h.seg_probs[s])
                else:
                    h.seg_probs[s] = 255
    else:
        h.update_map = 0

    h.simple = c.bit(128, h.simple)
    h.level = c.literal(6, h.level)
    h.sharpness = c.literal(3, h.sharpness)
    h.use_lf_delta = c.bit(128, h.use_lf_delta)
    if h.use_lf_delta:
        h.update_lf_delta = c.bit(128, h.update_lf_delta)
        if h.update_lf_delta:
            for i in range(4):
                h.ref_lf_delta[i] = optional_signed(c, 6, h.ref_lf_delta[i])
            for i in range(4):
                h.mode_lf_delta[i] = optional_signed(c, 6, h.mode_lf_delta[i])

    h.log2_parts = c.literal(2, h.log2_parts)

    h.base_q = c.literal(7, h.base_q)
    for i in range(5):
        h.dq[i] = optional_signed(c, 4, h.dq[i])

    h.refresh_entropy = c.bit(128, h.refresh_entropy)
    for i in range(len(DEFAULT_COEFF_PROBS)):
        if c.bit(COEFF_UPDATE_PROBS[i], None if c.reading else h.coeff_probs[i] != DEFAULT_COEFF_PROBS[i]):
            h.coeff_probs[i] = c.literal(8, h.coeff_probs[i])
        else:
            h.coeff_probs[i] = DEFAULT_COEFF_PROBS[i]

    h.use_skip = c.bit(128, h.use_skip)
    if h.use_skip:
        h.skip_prob = c.literal(8, h.skip_prob)


class Macroblock:
    def __init__(self):
        self.segment = 0
        self.skip = 0
        self.is_i4x4 = 0
        self.ymode = DC_PRED
        self.bmodes = [B_DC] * 16
        self.uvmode = DC_PRED


def modes_syntax(c, h, mb, top, left):
    """One macroblock's modes; top and left are the 4 neighbouring sub-block modes, updated."""
    if h.update_map:
        mb.segment = tree(c, SEGMENT_TREE, h.seg_probs, mb.segment)
    elif c.reading:
        mb.segment = 0
    if h.use_skip:
        mb.skip = c.bit(h.skip_prob, mb.skip)
    mb.is_i4x4 = 1 - c.bit(145, None if c.reading else not mb.is_i4x4)
    if not mb.is_i4x4:
        mb.ymode = tree(c, YMODE_TREE, YMODE_PROBS, mb.ymode)
        top[:] = [mb.ymode] * 4
        left[:] = [mb.ymode] * 4
    else:
        for y in range(4):
            for x in range(4):
                probs = BMODE_PROBS[(top[x] * 10 + left[y]) * 9:(top[x] * 10 + left[y]) * 9 + 9]
                m = tree(c, BMODE_TREE, probs, mb.bmodes[4 * y + x])
                mb.bmodes[4 * y + x] = m
                top[x] = m
                left[y] = m
    mb.uvmode = tree(c, UVMODE_TREE, UVMODE_PROBS, mb.uvmode)


def _coeff_probs(h, t, n, ctx):
    at = ((t * 8 + BANDS[n]) * 3 + ctx) * 11
    return h.coeff_probs[at:at + 11]


def _tokens(c, h, t, ctx, n):
    """One block's tokens (libwebp's GetCoeffs). Returns one past the last non-zero position."""
    p = _coeff_probs(h, t, n, ctx)
    while n < 16:
        if not c.bit(p[0]):
            return n
        while not c.bit(p[1]):
            n += 1
            if n == 16:
                return 16
            p = _coeff_probs(h, t, n, 0)
        if not c.bit(p[2]):
            next_ctx = 1
        else:
            next_ctx = 2
            if not c.bit(p[3]):
                if c.bit(p[4]):
                    c.bit(p[5])
            elif not c.bit(p[6]):
                if not c.bit(p[7]):
                    c.bit(159)
                else:
                    c.bit(165)
                    c.bit(145)
            else:
                bit1 = c.bit(p[8])
                bit0 = c.bit(p[9 + bit1])
                for prob in CAT_PROBS[2 * bit1 + bit0]:
                    c.bit(prob)
        c.bit(128)   # sign
        n += 1
        p = _coeff_probs(h, t, n, next_ctx)
    return 16


def residuals(c, h, mb, nz_top, nz_left, x):
    """Reads one macroblock's tokens, updating the non-zero contexts (libwebp's ParseResiduals)."""
    if h.use_skip and mb.skip:
        nz_top[x][0] = nz_left[0] = 0
        if not mb.is_i4x4:
            nz_top[x][1] = nz_left[1] = 0
        return
    if not mb.is_i4x4:
        nz = _tokens(c, h, 1, nz_top[x][1] + nz_left[1], 0)
        nz_top[x][1] = nz_left[1] = int(nz > 0)
        first, ac_type = 1, 0
    else:
        first, ac_type = 0, 3
    tnz = nz_top[x][0] & 0x0F
    lnz = nz_left[0] & 0x0F
    for _ in range(4):
        l = lnz & 1
        for _ in range(4):
            nz = _tokens(c, h, ac_type, l + (tnz & 1), first)
            l = int(nz > first)
            tnz = (tnz >> 1) | (l << 7)
        tnz >>= 4
        lnz = (lnz >> 1) | (l << 7)
    out_t, out_l = tnz, lnz >> 4
    for ch in (0, 2):
        tnz = nz_top[x][0] >> (4 + ch)
        lnz = nz_left[0] >> (4 + ch)
        for _ in range(2):
            l = lnz & 1
            for _ in range(2):
                nz = _tokens(c, h, 2, l + (tnz & 1), 0)
                l = int(nz > 0)
                tnz = (tnz >> 1) | (l << 3)
            tnz >>= 2
            lnz = (lnz >> 1) | (l << 5)
        out_t |= (tnz << 4) << ch
        out_l |= (lnz & 0xF0) << ch
    nz_top[x][0] = out_t & 0xFF
    nz_left[0] = out_l & 0xFF


class Frame:
    def __init__(self):
        self.tag_profile = 0
        self.dims = b""
        self.width = self.height = 0
        self.header = Header()
        self.mbs = []          # rows of Macroblock
        self.row_tokens = []   # per row: list of (prob, bit)


def parse(vp8):
    """Parses a 'VP8 ' chunk payload. Raises ValueError if any partition runs out of data."""
    f = Frame()
    bits = vp8[0] | (vp8[1] << 8) | (vp8[2] << 16)
    assert bits & 1 == 0 and vp8[3:6] == b"\x9d\x01\x2a", "not a VP8 key frame"
    f.tag_profile = (bits >> 1) & 7
    first_len = bits >> 5
    f.dims = vp8[6:10]
    f.width = (vp8[6] | (vp8[7] << 8)) & 0x3FFF
    f.height = (vp8[8] | (vp8[9] << 8)) & 0x3FFF
    mb_w, mb_h = (f.width + 15) >> 4, (f.height + 15) >> 4
    first = vp8[10:10 + first_len]
    rest = vp8[10 + first_len:]

    r = Reader(BoolDecoder(first))
    h = f.header
    header_syntax(r, h)

    count = 1 << h.log2_parts
    sizes_len = 3 * (count - 1)
    starts, pos = [], sizes_len
    for p in range(count - 1):
        size = rest[3 * p] | (rest[3 * p + 1] << 8) | (rest[3 * p + 2] << 16)
        starts.append((pos, size))
        pos += size
    starts.append((pos, len(rest) - pos))
    parts = [BoolDecoder(rest[s:s + n]) for s, n in starts]

    top = [[B_DC] * 4 for _ in range(mb_w)]
    nz_top = [[0, 0] for _ in range(mb_w)]
    for y in range(mb_h):
        left = [B_DC] * 4
        row = []
        for x in range(mb_w):
            mb = Macroblock()
            modes_syntax(r, h, mb, top[x], left)
            row.append(mb)
        f.mbs.append(row)

        log = []
        tokens = Reader(parts[y % count], log)
        nz_left = [0, 0]
        for x in range(mb_w):
            residuals(tokens, h, row[x], nz_top, nz_left, x)
        f.row_tokens.append(log)

    if r.d.overrun > 2 or any(p.overrun > 2 for p in parts):
        raise ValueError("a partition ran out of data")
    return f


def write(f):
    """Writes the frame as a 'VP8 ' chunk payload, with the token partitions the header asks for."""
    h = f.header
    w = Writer()
    header_syntax(w, h)
    mb_w = len(f.mbs[0])
    top = [[B_DC] * 4 for _ in range(mb_w)]
    for row in f.mbs:
        left = [B_DC] * 4
        for x, mb in enumerate(row):
            modes_syntax(w, h, mb, top[x], left)
    first = w.e.finish()

    count = 1 << h.log2_parts
    encoders = [BoolEncoder() for _ in range(count)]
    for y, log in enumerate(f.row_tokens):
        e = encoders[y % count]
        for prob, bit in log:
            e.put(bit, prob)
    parts = [e.finish() for e in encoders]

    tag = (f.tag_profile << 1) | (1 << 4) | (len(first) << 5)
    out = bytearray(tag.to_bytes(3, "little") + b"\x9d\x01\x2a" + f.dims + first)
    for p in parts[:-1]:
        out += len(p).to_bytes(3, "little")
    for p in parts:
        out += p
    return bytes(out)


def features(f):
    """What the frame exercises, for the manifest."""
    h = f.header
    mbs = [mb for row in f.mbs for mb in row]
    i4 = [mb for mb in mbs if mb.is_i4x4]
    return {
        "filter": "none" if h.level == 0 else "simple" if h.simple else "normal",
        "filterLevel": h.level,
        "sharpness": h.sharpness,
        "loopFilterDeltas": bool(h.use_lf_delta and h.update_lf_delta and (h.ref_lf_delta[0] or h.mode_lf_delta[0])),
        "segmentation": bool(h.use_segment),
        "segmentMap": bool(h.update_map),
        "segmentData": "none" if not h.update_data else "absolute" if h.absolute_delta else "delta",
        "partitions": 1 << h.log2_parts,
        "quantizer": h.base_q,
        "quantizerDeltas": [d for d in h.dq],
        "skipProbability": bool(h.use_skip),
        "skippedI16": sum(1 for mb in mbs if h.use_skip and mb.skip and not mb.is_i4x4),
        "skippedI4": sum(1 for mb in i4 if h.use_skip and mb.skip),
        "i16Macroblocks": len(mbs) - len(i4),
        "i4Macroblocks": len(i4),
        "i16Modes": sorted({mb.ymode for mb in mbs if not mb.is_i4x4}),
        "i4Modes": sorted({m for mb in i4 for m in mb.bmodes}),
        "uvModes": sorted({mb.uvmode for mb in mbs}),
    }


DEFAULT_COEFF_PROBS = [
    128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
    128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
    128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
    253, 136, 254, 255, 228, 219, 128, 128, 128, 128, 128,
    189, 129, 242, 255, 227, 213, 255, 219, 128, 128, 128,
    106, 126, 227, 252, 214, 209, 255, 255, 128, 128, 128,
    1, 98, 248, 255, 236, 226, 255, 255, 128, 128, 128,
    181, 133, 238, 254, 221, 234, 255, 154, 128, 128, 128,
    78, 134, 202, 247, 198, 180, 255, 219, 128, 128, 128,
    1, 185, 249, 255, 243, 255, 128, 128, 128, 128, 128,
    184, 150, 247, 255, 236, 224, 128, 128, 128, 128, 128,
    77, 110, 216, 255, 236, 230, 128, 128, 128, 128, 128,
    1, 101, 251, 255, 241, 255, 128, 128, 128, 128, 128,
    170, 139, 241, 252, 236, 209, 255, 255, 128, 128, 128,
    37, 116, 196, 243, 228, 255, 255, 255, 128, 128, 128,
    1, 204, 254, 255, 245, 255, 128, 128, 128, 128, 128,
    207, 160, 250, 255, 238, 128, 128, 128, 128, 128, 128,
    102, 103, 231, 255, 211, 171, 128, 128, 128, 128, 128,
    1, 152, 252, 255, 240, 255, 128, 128, 128, 128, 128,
    177, 135, 243, 255, 234, 225, 128, 128, 128, 128, 128,
    80, 129, 211, 255, 194, 224, 128, 128, 128, 128, 128,
    1, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
    246, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
    255, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
    198, 35, 237, 223, 193, 187, 162, 160, 145, 155, 62,
    131, 45, 198, 221, 172, 176, 220, 157, 252, 221, 1,
    68, 47, 146, 208, 149, 167, 221, 162, 255, 223, 128,
    1, 149, 241, 255, 221, 224, 255, 255, 128, 128, 128,
    184, 141, 234, 253, 222, 220, 255, 199, 128, 128, 128,
    81, 99, 181, 242, 176, 190, 249, 202, 255, 255, 128,
    1, 129, 232, 253, 214, 197, 242, 196, 255, 255, 128,
    99, 121, 210, 250, 201, 198, 255, 202, 128, 128, 128,
    23, 91, 163, 242, 170, 187, 247, 210, 255, 255, 128,
    1, 200, 246, 255, 234, 255, 128, 128, 128, 128, 128,
    109, 178, 241, 255, 231, 245, 255, 255, 128, 128, 128,
    44, 130, 201, 253, 205, 192, 255, 255, 128, 128, 128,
    1, 132, 239, 251, 219, 209, 255, 165, 128, 128, 128,
    94, 136, 225, 251, 218, 190, 255, 255, 128, 128, 128,
    22, 100, 174, 245, 186, 161, 255, 199, 128, 128, 128,
    1, 182, 249, 255, 232, 235, 128, 128, 128, 128, 128,
    124, 143, 241, 255, 227, 234, 128, 128, 128, 128, 128,
    35, 77, 181, 251, 193, 211, 255, 205, 128, 128, 128,
    1, 157, 247, 255, 236, 231, 255, 255, 128, 128, 128,
    121, 141, 235, 255, 225, 227, 255, 255, 128, 128, 128,
    45, 99, 188, 251, 195, 217, 255, 224, 128, 128, 128,
    1, 1, 251, 255, 213, 255, 128, 128, 128, 128, 128,
    203, 1, 248, 255, 255, 128, 128, 128, 128, 128, 128,
    137, 1, 177, 255, 224, 255, 128, 128, 128, 128, 128,
    253, 9, 248, 251, 207, 208, 255, 192, 128, 128, 128,
    175, 13, 224, 243, 193, 185, 249, 198, 255, 255, 128,
    73, 17, 171, 221, 161, 179, 236, 167, 255, 234, 128,
    1, 95, 247, 253, 212, 183, 255, 255, 128, 128, 128,
    239, 90, 244, 250, 211, 209, 255, 255, 128, 128, 128,
    155, 77, 195, 248, 188, 195, 255, 255, 128, 128, 128,
    1, 24, 239, 251, 218, 219, 255, 205, 128, 128, 128,
    201, 51, 219, 255, 196, 186, 128, 128, 128, 128, 128,
    69, 46, 190, 239, 201, 218, 255, 228, 128, 128, 128,
    1, 191, 251, 255, 255, 128, 128, 128, 128, 128, 128,
    223, 165, 249, 255, 213, 255, 128, 128, 128, 128, 128,
    141, 124, 248, 255, 255, 128, 128, 128, 128, 128, 128,
    1, 16, 248, 255, 255, 128, 128, 128, 128, 128, 128,
    190, 36, 230, 255, 236, 255, 128, 128, 128, 128, 128,
    149, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
    1, 226, 255, 128, 128, 128, 128, 128, 128, 128, 128,
    247, 192, 255, 128, 128, 128, 128, 128, 128, 128, 128,
    240, 128, 255, 128, 128, 128, 128, 128, 128, 128, 128,
    1, 134, 252, 255, 255, 128, 128, 128, 128, 128, 128,
    213, 62, 250, 255, 255, 128, 128, 128, 128, 128, 128,
    55, 93, 255, 128, 128, 128, 128, 128, 128, 128, 128,
    128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
    128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
    128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
    202, 24, 213, 235, 186, 191, 220, 160, 240, 175, 255,
    126, 38, 182, 232, 169, 184, 228, 174, 255, 187, 128,
    61, 46, 138, 219, 151, 178, 240, 170, 255, 216, 128,
    1, 112, 230, 250, 199, 191, 247, 159, 255, 255, 128,
    166, 109, 228, 252, 211, 215, 255, 174, 128, 128, 128,
    39, 77, 162, 232, 172, 180, 245, 178, 255, 255, 128,
    1, 52, 220, 246, 198, 199, 249, 220, 255, 255, 128,
    124, 74, 191, 243, 183, 193, 250, 221, 255, 255, 128,
    24, 71, 130, 219, 154, 170, 243, 182, 255, 255, 128,
    1, 182, 225, 249, 219, 240, 255, 224, 128, 128, 128,
    149, 150, 226, 252, 216, 205, 255, 171, 128, 128, 128,
    28, 108, 170, 242, 183, 194, 254, 223, 255, 255, 128,
    1, 81, 230, 252, 204, 203, 255, 192, 128, 128, 128,
    123, 102, 209, 247, 188, 196, 255, 233, 128, 128, 128,
    20, 95, 153, 243, 164, 173, 255, 203, 128, 128, 128,
    1, 222, 248, 255, 216, 213, 128, 128, 128, 128, 128,
    168, 175, 246, 252, 235, 205, 255, 255, 128, 128, 128,
    47, 116, 215, 255, 211, 212, 255, 255, 128, 128, 128,
    1, 121, 236, 253, 212, 214, 255, 255, 128, 128, 128,
    141, 84, 213, 252, 201, 202, 255, 219, 128, 128, 128,
    42, 80, 160, 240, 162, 185, 255, 205, 128, 128, 128,
    1, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
    244, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
    238, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
]

COEFF_UPDATE_PROBS = [
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    176, 246, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    223, 241, 252, 255, 255, 255, 255, 255, 255, 255, 255,
    249, 253, 253, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 244, 252, 255, 255, 255, 255, 255, 255, 255, 255,
    234, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    253, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 246, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    239, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    254, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 248, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    251, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    251, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    254, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 254, 253, 255, 254, 255, 255, 255, 255, 255, 255,
    250, 255, 254, 255, 254, 255, 255, 255, 255, 255, 255,
    254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    217, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    225, 252, 241, 253, 255, 255, 254, 255, 255, 255, 255,
    234, 250, 241, 250, 253, 255, 253, 254, 255, 255, 255,
    255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    223, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    238, 253, 254, 254, 255, 255, 255, 255, 255, 255, 255,
    255, 248, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    249, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 253, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    247, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    252, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    253, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 254, 253, 255, 255, 255, 255, 255, 255, 255, 255,
    250, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    186, 251, 250, 255, 255, 255, 255, 255, 255, 255, 255,
    234, 251, 244, 254, 255, 255, 255, 255, 255, 255, 255,
    251, 251, 243, 253, 254, 255, 254, 255, 255, 255, 255,
    255, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    236, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    251, 253, 253, 254, 254, 255, 255, 255, 255, 255, 255,
    255, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    254, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    254, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    248, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    250, 254, 252, 254, 255, 255, 255, 255, 255, 255, 255,
    248, 254, 249, 253, 255, 255, 255, 255, 255, 255, 255,
    255, 253, 253, 255, 255, 255, 255, 255, 255, 255, 255,
    246, 253, 253, 255, 255, 255, 255, 255, 255, 255, 255,
    252, 254, 251, 254, 254, 255, 255, 255, 255, 255, 255,
    255, 254, 252, 255, 255, 255, 255, 255, 255, 255, 255,
    248, 254, 253, 255, 255, 255, 255, 255, 255, 255, 255,
    253, 255, 254, 254, 255, 255, 255, 255, 255, 255, 255,
    255, 251, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    245, 251, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    253, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 251, 253, 255, 255, 255, 255, 255, 255, 255, 255,
    252, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 252, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    249, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 253, 255, 255, 255, 255, 255, 255, 255, 255,
    250, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
]

BMODE_PROBS = [
    231, 120, 48, 89, 115, 113, 120, 152, 112,
    152, 179, 64, 126, 170, 118, 46, 70, 95,
    175, 69, 143, 80, 85, 82, 72, 155, 103,
    56, 58, 10, 171, 218, 189, 17, 13, 152,
    114, 26, 17, 163, 44, 195, 21, 10, 173,
    121, 24, 80, 195, 26, 62, 44, 64, 85,
    144, 71, 10, 38, 171, 213, 144, 34, 26,
    170, 46, 55, 19, 136, 160, 33, 206, 71,
    63, 20, 8, 114, 114, 208, 12, 9, 226,
    81, 40, 11, 96, 182, 84, 29, 16, 36,
    134, 183, 89, 137, 98, 101, 106, 165, 148,
    72, 187, 100, 130, 157, 111, 32, 75, 80,
    66, 102, 167, 99, 74, 62, 40, 234, 128,
    41, 53, 9, 178, 241, 141, 26, 8, 107,
    74, 43, 26, 146, 73, 166, 49, 23, 157,
    65, 38, 105, 160, 51, 52, 31, 115, 128,
    104, 79, 12, 27, 217, 255, 87, 17, 7,
    87, 68, 71, 44, 114, 51, 15, 186, 23,
    47, 41, 14, 110, 182, 183, 21, 17, 194,
    66, 45, 25, 102, 197, 189, 23, 18, 22,
    88, 88, 147, 150, 42, 46, 45, 196, 205,
    43, 97, 183, 117, 85, 38, 35, 179, 61,
    39, 53, 200, 87, 26, 21, 43, 232, 171,
    56, 34, 51, 104, 114, 102, 29, 93, 77,
    39, 28, 85, 171, 58, 165, 90, 98, 64,
    34, 22, 116, 206, 23, 34, 43, 166, 73,
    107, 54, 32, 26, 51, 1, 81, 43, 31,
    68, 25, 106, 22, 64, 171, 36, 225, 114,
    34, 19, 21, 102, 132, 188, 16, 76, 124,
    62, 18, 78, 95, 85, 57, 50, 48, 51,
    193, 101, 35, 159, 215, 111, 89, 46, 111,
    60, 148, 31, 172, 219, 228, 21, 18, 111,
    112, 113, 77, 85, 179, 255, 38, 120, 114,
    40, 42, 1, 196, 245, 209, 10, 25, 109,
    88, 43, 29, 140, 166, 213, 37, 43, 154,
    61, 63, 30, 155, 67, 45, 68, 1, 209,
    100, 80, 8, 43, 154, 1, 51, 26, 71,
    142, 78, 78, 16, 255, 128, 34, 197, 171,
    41, 40, 5, 102, 211, 183, 4, 1, 221,
    51, 50, 17, 168, 209, 192, 23, 25, 82,
    138, 31, 36, 171, 27, 166, 38, 44, 229,
    67, 87, 58, 169, 82, 115, 26, 59, 179,
    63, 59, 90, 180, 59, 166, 93, 73, 154,
    40, 40, 21, 116, 143, 209, 34, 39, 175,
    47, 15, 16, 183, 34, 223, 49, 45, 183,
    46, 17, 33, 183, 6, 98, 15, 32, 183,
    57, 46, 22, 24, 128, 1, 54, 17, 37,
    65, 32, 73, 115, 28, 128, 23, 128, 205,
    40, 3, 9, 115, 51, 192, 18, 6, 223,
    87, 37, 9, 115, 59, 77, 64, 21, 47,
    104, 55, 44, 218, 9, 54, 53, 130, 226,
    64, 90, 70, 205, 40, 41, 23, 26, 57,
    54, 57, 112, 184, 5, 41, 38, 166, 213,
    30, 34, 26, 133, 152, 116, 10, 32, 134,
    39, 19, 53, 221, 26, 114, 32, 73, 255,
    31, 9, 65, 234, 2, 15, 1, 118, 73,
    75, 32, 12, 51, 192, 255, 160, 43, 51,
    88, 31, 35, 67, 102, 85, 55, 186, 85,
    56, 21, 23, 111, 59, 205, 45, 37, 192,
    55, 38, 70, 124, 73, 102, 1, 34, 98,
    125, 98, 42, 88, 104, 85, 117, 175, 82,
    95, 84, 53, 89, 128, 100, 113, 101, 45,
    75, 79, 123, 47, 51, 128, 81, 171, 1,
    57, 17, 5, 71, 102, 57, 53, 41, 49,
    38, 33, 13, 121, 57, 73, 26, 1, 85,
    41, 10, 67, 138, 77, 110, 90, 47, 114,
    115, 21, 2, 10, 102, 255, 166, 23, 6,
    101, 29, 16, 10, 85, 128, 101, 196, 26,
    57, 18, 10, 102, 102, 213, 34, 20, 43,
    117, 20, 15, 36, 163, 128, 68, 1, 26,
    102, 61, 71, 37, 34, 53, 31, 243, 192,
    69, 60, 71, 38, 73, 119, 28, 222, 37,
    68, 45, 128, 34, 1, 47, 11, 245, 171,
    62, 17, 19, 70, 146, 85, 55, 62, 70,
    37, 43, 37, 154, 100, 163, 85, 160, 1,
    63, 9, 92, 136, 28, 64, 32, 201, 85,
    75, 15, 9, 9, 64, 255, 184, 119, 16,
    86, 6, 28, 5, 64, 255, 25, 248, 1,
    56, 8, 17, 132, 137, 255, 55, 116, 128,
    58, 15, 20, 82, 135, 57, 26, 121, 40,
    164, 50, 31, 137, 154, 133, 25, 35, 218,
    51, 103, 44, 131, 131, 123, 31, 6, 158,
    86, 40, 64, 135, 148, 224, 45, 183, 128,
    22, 26, 17, 131, 240, 154, 14, 1, 209,
    45, 16, 21, 91, 64, 222, 7, 1, 197,
    56, 21, 39, 155, 60, 138, 23, 102, 213,
    83, 12, 13, 54, 192, 255, 68, 47, 28,
    85, 26, 85, 85, 128, 128, 32, 146, 171,
    18, 11, 7, 63, 144, 171, 4, 4, 246,
    35, 27, 10, 146, 174, 171, 12, 26, 128,
    190, 80, 35, 99, 180, 80, 126, 54, 45,
    85, 126, 47, 87, 176, 51, 41, 20, 32,
    101, 75, 128, 139, 118, 146, 116, 128, 85,
    56, 41, 15, 176, 236, 85, 37, 9, 62,
    71, 30, 17, 119, 118, 255, 17, 18, 138,
    101, 38, 60, 138, 55, 70, 43, 26, 142,
    146, 36, 19, 30, 171, 255, 97, 27, 20,
    138, 45, 61, 62, 219, 1, 81, 188, 64,
    32, 41, 20, 117, 151, 142, 20, 21, 163,
    112, 19, 12, 61, 195, 128, 48, 4, 24,
]
