// Ported from libwebp src/dec/vp8_dec.c, tree_dec.c, quant_dec.c, frame_dec.c and io_dec.c.
// Copyright 2010 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

using System.Buffers;
using System.Runtime.CompilerServices;

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// Decodes one VP8 key frame, macroblock row by macroblock row, as libwebp's single threaded
/// decoder does: parse a row's modes and tokens, reconstruct it into a row cache, loop filter it,
/// then convert the finished rows to RGB with the fancy upsampler. Memory is a few rows wide, never
/// the whole frame, and every buffer is rented from the shared array pools.
/// </summary>
/// <remarks>
/// The order of every step that touches shared samples (reconstruction, the per-macroblock filter
/// order, which rows the filter may still change and when they are released to the upsampler) is
/// libwebp's, because the output depends on it bit for bit.
/// </remarks>
internal sealed class Vp8FrameDecoder : IDisposable
{
    private const int MaxPartitions = 8;
    private const int NumSegments = 4;

    // Offsets into the macroblock work area (libwebp's yuv_b): a 16x16 luma block with a row of
    // samples above (plus 4 to the above right) and a column to the left, then the two 8x8 chroma
    // blocks side by side with the same borders. Stride Vp8Dsp.Bps.
    private const int Bps = Vp8Dsp.Bps;
    private const int YOff = Bps * 1 + 8;
    private const int UOff = YOff + Bps * 16 + Bps;
    private const int VOff = UOff + 16;
    private const int WorkSize = Bps * 17 + Bps * 9;

    // Expanded coefficient probabilities: [type][position 0..16][context][probability], so a
    // position indexes its band's probabilities directly (libwebp's bands_ptr).
    private const int ProbsPerPosition = Vp8Tables.NumContexts * Vp8Tables.NumProbas;
    private const int ProbsPerType = 17 * ProbsPerPosition;

    // Rows at the bottom of a macroblock row held back from output until the next row has been
    // filtered, for no, simple and normal filtering. The simple filter reads 2 luma rows above an
    // edge and changes 1. The normal filter reads 4 and changes 3, in chroma too, and 4 chroma
    // rows cover 8 luma rows once upsampled.
    private static ReadOnlySpan<byte> FilterExtraRows => [0, 2, 8];

    private readonly int _width;
    private readonly int _height;
    private readonly int _mbWidth;
    private readonly int _mbHeight;
    private readonly bool _vectorised;

    // Segment header (RFC 6386 9.3).
    private bool _useSegment;
    private bool _updateMap;
    private bool _absoluteDelta = true;
    private Int4 _segmentQuantizer;
    private Int4 _segmentFilterLevel;
    private Int4 _segmentProbs;   // three used

    // Filter header (RFC 6386 9.4).
    private bool _simpleFilter;
    private int _filterLevel;
    private int _sharpness;
    private bool _useLfDelta;
    private Int4 _refLfDelta;
    private Int4 _modeLfDelta;
    private int _filterType;      // 0 off, 1 simple, 2 normal

    // Token partitions (RFC 6386 9.5): offset and length within the data after partition 0.
    private int _partitionMask;
    private Int8 _partitionStart;
    private Int8 _partitionLength;
    private PartitionStates _partitions;

    // Dequantisation factors per segment (RFC 6386 9.6, 14.1).
    private Int4 _y1Dc, _y1Ac, _y2Dc, _y2Ac, _uvDc, _uvAc;

    private bool _useSkipProba;
    private int _skipProba;

    // Loop filter parameters per segment and per (i16, i4) mode: index segment * 2 + isI4x4.
    private Int8 _fLimit, _fInnerLevel, _fHevThreshold;

    // Rented buffers.
    private byte[] _coeffProbs;
    private Macroblock[] _mbs;
    private byte[] _modes;        // 16 sub-block modes per macroblock of the row being decoded
    private byte[] _intraTop;     // 4 sub-block modes per macroblock, from the row above
    private short[] _coeffs;      // 384 per macroblock of the row: 16 Y, 4 U, 4 V blocks of 16
    private byte[] _topSamples;   // 32 per macroblock: last Y row (16), U row (8), V row (8)
    private byte[] _work;
    private byte[] _cacheY;
    private byte[] _cacheU;
    private byte[] _cacheV;
    private byte[] _upsampleRows; // the row the fancy upsampler carries over between calls

    // Left neighbour contexts within the row being parsed.
    private Int4 _intraLeft;
    private int _nzLeft;
    private int _nzDcLeft;

    private int _yStride;
    private int _uvStride;
    private int _extraRows;

    /// <summary>
    /// <paramref name="vectorised"/> chooses the vector kernels over the scalar ones; it is false
    /// on hardware without vector support and in tests, to cover the scalar ones.
    /// </summary>
    public Vp8FrameDecoder(int width, int height, bool vectorised)
    {
        _width = width;
        _height = height;
        _vectorised = vectorised;
        _mbWidth = (width + 15) >> 4;
        _mbHeight = (height + 15) >> 4;
        _coeffProbs = ArrayPool<byte>.Shared.Rent(Vp8Tables.NumTypes * ProbsPerType);
        _mbs = [];
        _modes = _intraTop = _topSamples = _work = _cacheY = _cacheU = _cacheV = _upsampleRows = [];
        _coeffs = [];
    }

    private static ImagingException Corrupt(string message) => ImagingException.Corrupt(ImageFormat.WebP, message);

    // ------------------------------------------------------------------------------------- headers

    /// <summary>
    /// Reads the rest of the frame header from partition 0 and locates the token partitions in
    /// <paramref name="tokenData"/>, everything after partition 0.
    /// </summary>
    public void ParseHeaders(ref Vp8BoolDecoder br, ReadOnlySpan<byte> tokenData)
    {
        br.GetBit(0x80);   // colour space: VP8 defines only one
        br.GetBit(0x80);   // clamping type: libwebp always clamps

        ParseSegmentHeader(ref br);
        if (br.Eof)
            throw Corrupt("The VP8 segment header is truncated.");

        ParseFilterHeader(ref br);
        if (br.Eof)
            throw Corrupt("The VP8 filter header is truncated.");

        ParsePartitions(ref br, tokenData);
        ParseQuantizers(ref br);
        br.GetBit(0x80);   // refresh_entropy_probs: meaningless with a single frame
        ParseProbabilities(ref br);
    }

    private void ParseSegmentHeader(ref Vp8BoolDecoder br)
    {
        _segmentProbs[0] = _segmentProbs[1] = _segmentProbs[2] = 255;
        _useSegment = br.GetBit(0x80) != 0;
        if (!_useSegment)
            return;

        _updateMap = br.GetBit(0x80) != 0;
        if (br.GetBit(0x80) != 0)
        {
            // Segment data: quantiser and filter level per segment, absolute or as deltas.
            _absoluteDelta = br.GetBit(0x80) != 0;
            for (int s = 0; s < NumSegments; s++)
                _segmentQuantizer[s] = br.GetBit(0x80) != 0 ? br.GetSignedValue(7) : 0;
            for (int s = 0; s < NumSegments; s++)
                _segmentFilterLevel[s] = br.GetBit(0x80) != 0 ? br.GetSignedValue(6) : 0;
        }

        if (_updateMap)
        {
            for (int s = 0; s < 3; s++)
                _segmentProbs[s] = br.GetBit(0x80) != 0 ? br.GetValue(8) : 255;
        }
    }

    private void ParseFilterHeader(ref Vp8BoolDecoder br)
    {
        _simpleFilter = br.GetBit(0x80) != 0;
        _filterLevel = br.GetValue(6);
        _sharpness = br.GetValue(3);
        _useLfDelta = br.GetBit(0x80) != 0;
        if (_useLfDelta && br.GetBit(0x80) != 0)
        {
            for (int i = 0; i < 4; i++)
            {
                if (br.GetBit(0x80) != 0)
                    _refLfDelta[i] = br.GetSignedValue(6);
            }

            for (int i = 0; i < 4; i++)
            {
                if (br.GetBit(0x80) != 0)
                    _modeLfDelta[i] = br.GetSignedValue(6);
            }
        }

        _filterType = _filterLevel == 0 ? 0 : _simpleFilter ? 1 : 2;
    }

    private void ParsePartitions(ref Vp8BoolDecoder br, ReadOnlySpan<byte> data)
    {
        int lastPart = (1 << br.GetValue(2)) - 1;
        _partitionMask = lastPart;

        // Each partition but the last is preceded by its 3-byte size; the last takes the rest.
        if (data.Length < 3 * lastPart)
            throw Corrupt("The VP8 partition sizes are truncated.");

        int partStart = 3 * lastPart;
        int sizeLeft = data.Length - partStart;
        for (int p = 0; p < lastPart; p++)
        {
            int size = data[3 * p] | (data[3 * p + 1] << 8) | (data[3 * p + 2] << 16);
            if (size > sizeLeft)
                size = sizeLeft;
            SetPartition(p, data, partStart, size);
            partStart += size;
            sizeLeft -= size;
        }

        SetPartition(lastPart, data, partStart, sizeLeft);

        // libwebp rejects an empty last partition as truncated data rather than decoding zeros.
        if (sizeLeft == 0)
            throw Corrupt("The last VP8 token partition is empty.");
    }

    private void SetPartition(int p, ReadOnlySpan<byte> data, int start, int length)
    {
        _partitionStart[p] = start;
        _partitionLength[p] = length;
        _partitions[p] = new Vp8BoolDecoder(data.Slice(start, length)).Save();
    }

    private void ParseQuantizers(ref Vp8BoolDecoder br)
    {
        int baseQ = br.GetValue(7);
        int dqY1Dc = br.GetBit(0x80) != 0 ? br.GetSignedValue(4) : 0;
        int dqY2Dc = br.GetBit(0x80) != 0 ? br.GetSignedValue(4) : 0;
        int dqY2Ac = br.GetBit(0x80) != 0 ? br.GetSignedValue(4) : 0;
        int dqUvDc = br.GetBit(0x80) != 0 ? br.GetSignedValue(4) : 0;
        int dqUvAc = br.GetBit(0x80) != 0 ? br.GetSignedValue(4) : 0;

        var dc = Vp8Tables.DcTable;
        var ac = Vp8Tables.AcTable;
        for (int s = 0; s < NumSegments; s++)
        {
            int q;
            if (_useSegment)
            {
                q = _segmentQuantizer[s];
                if (!_absoluteDelta)
                    q += baseQ;
            }
            else if (s > 0)
            {
                _y1Dc[s] = _y1Dc[0];
                _y1Ac[s] = _y1Ac[0];
                _y2Dc[s] = _y2Dc[0];
                _y2Ac[s] = _y2Ac[0];
                _uvDc[s] = _uvDc[0];
                _uvAc[s] = _uvAc[0];
                continue;
            }
            else
            {
                q = baseQ;
            }

            _y1Dc[s] = dc[Clip(q + dqY1Dc, 127)];
            _y1Ac[s] = ac[Clip(q, 127)];
            _y2Dc[s] = dc[Clip(q + dqY2Dc, 127)] * 2;
            // x * 155 / 100 for every x in [0, 284], as libwebp computes it.
            _y2Ac[s] = Math.Max(8, (ac[Clip(q + dqY2Ac, 127)] * 101581) >> 16);
            _uvDc[s] = dc[Clip(q + dqUvDc, 117)];
            _uvAc[s] = ac[Clip(q + dqUvAc, 127)];
        }
    }

    private static int Clip(int v, int max) => v < 0 ? 0 : v > max ? max : v;

    private void ParseProbabilities(ref Vp8BoolDecoder br)
    {
        var defaults = Vp8Tables.DefaultCoeffProbs;
        var updates = Vp8Tables.CoeffUpdateProbs;
        var bands = Vp8Tables.Bands;
        var probs = _coeffProbs.AsSpan(0, Vp8Tables.NumTypes * ProbsPerType);
        Span<byte> bandProbs = stackalloc byte[Vp8Tables.NumBands * ProbsPerPosition];

        for (int t = 0; t < Vp8Tables.NumTypes; t++)
        {
            int typeBase = t * Vp8Tables.NumBands * ProbsPerPosition;
            for (int i = 0; i < bandProbs.Length; i++)
            {
                bandProbs[i] = br.GetBit(updates[typeBase + i]) != 0
                    ? (byte)br.GetValue(8)
                    : defaults[typeBase + i];
            }

            for (int n = 0; n <= 16; n++)
                bandProbs.Slice(bands[n] * ProbsPerPosition, ProbsPerPosition).CopyTo(probs[(t * ProbsPerType + n * ProbsPerPosition)..]);
        }

        _useSkipProba = br.GetBit(0x80) != 0;
        if (_useSkipProba)
            _skipProba = br.GetValue(8);
    }

    // ------------------------------------------------------------------------------------- decoding

    /// <summary>
    /// Decodes every macroblock row and writes RGB, 3 bytes per pixel, rows top first.
    /// <paramref name="br"/> must be the partition 0 decoder that <see cref="ParseHeaders"/> used.
    /// </summary>
    public void Decode(ref Vp8BoolDecoder br, ReadOnlySpan<byte> tokenData, Span<byte> rgb)
    {
        Allocate();
        PrecomputeFilterStrengths();

        for (int mbY = 0; mbY < _mbHeight; mbY++)
        {
            int part = mbY & _partitionMask;
            var tokens = new Vp8BoolDecoder(tokenData.Slice(_partitionStart[part], _partitionLength[part]), _partitions[part]);

            for (int mbX = 0; mbX < _mbWidth; mbX++)
                ParseIntraMode(ref br, mbX);
            if (br.Eof)
                throw Corrupt("The VP8 first partition ends before the last macroblock's modes.");

            for (int mbX = 0; mbX < _mbWidth; mbX++)
            {
                DecodeMacroblock(ref tokens, mbX);
                if (tokens.Eof)
                    throw Corrupt("A VP8 token partition ends before its last macroblock.");
            }

            _partitions[part] = tokens.Save();

            // Start of the next row: no left neighbour.
            _nzLeft = 0;
            _nzDcLeft = 0;
            _intraLeft = default;

            ReconstructRow(mbY);
            FinishRow(mbY, rgb);
        }
    }

    private void Allocate()
    {
        int mbW = _mbWidth;
        _extraRows = FilterExtraRows[_filterType];
        _yStride = 16 * mbW;
        _uvStride = 8 * mbW;

        _mbs = ArrayPool<Macroblock>.Shared.Rent(mbW);
        _mbs.AsSpan(0, mbW).Clear();   // top non-zero contexts start empty
        _modes = ArrayPool<byte>.Shared.Rent(16 * mbW);
        _intraTop = ArrayPool<byte>.Shared.Rent(4 * mbW);
        _intraTop.AsSpan(0, 4 * mbW).Clear();   // B_DC_PRED above the first row
        _coeffs = ArrayPool<short>.Shared.Rent(384 * mbW);
        _topSamples = ArrayPool<byte>.Shared.Rent(32 * mbW);
        _work = ArrayPool<byte>.Shared.Rent(WorkSize);
        _cacheY = ArrayPool<byte>.Shared.Rent((_extraRows + 16) * _yStride);
        _cacheU = ArrayPool<byte>.Shared.Rent((_extraRows / 2 + 8) * _uvStride);
        _cacheV = ArrayPool<byte>.Shared.Rent((_extraRows / 2 + 8) * _uvStride);
        _upsampleRows = ArrayPool<byte>.Shared.Rent(_width + 2 * ((_width + 1) >> 1));
    }

    private void PrecomputeFilterStrengths()
    {
        if (_filterType == 0)
            return;

        for (int s = 0; s < NumSegments; s++)
        {
            int baseLevel;
            if (_useSegment)
            {
                baseLevel = _segmentFilterLevel[s];
                if (!_absoluteDelta)
                    baseLevel += _filterLevel;
            }
            else
            {
                baseLevel = _filterLevel;
            }

            for (int i4x4 = 0; i4x4 <= 1; i4x4++)
            {
                int level = baseLevel;
                if (_useLfDelta)
                {
                    level += _refLfDelta[0];   // intra frame
                    if (i4x4 != 0)
                        level += _modeLfDelta[0];   // B_PRED
                }

                level = Clip(level, 63);
                int at = s * 2 + i4x4;
                if (level > 0)
                {
                    int innerLevel = level;
                    if (_sharpness > 0)
                    {
                        innerLevel >>= _sharpness > 4 ? 2 : 1;
                        if (innerLevel > 9 - _sharpness)
                            innerLevel = 9 - _sharpness;
                    }

                    if (innerLevel < 1)
                        innerLevel = 1;
                    _fInnerLevel[at] = innerLevel;
                    _fLimit[at] = 2 * level + innerLevel;
                    _fHevThreshold[at] = level >= 40 ? 2 : level >= 15 ? 1 : 0;
                }
                else
                {
                    _fLimit[at] = 0;   // no filtering
                }
            }
        }
    }

    // ------------------------------------------------------------------------------------- parsing

    private void ParseIntraMode(ref Vp8BoolDecoder br, int mbX)
    {
        ref var mb = ref _mbs[mbX];
        var top = _intraTop.AsSpan(4 * mbX, 4);
        var modes = _modes.AsSpan(16 * mbX, 16);

        if (_updateMap)
        {
            mb.Segment = (byte)(br.GetBit(_segmentProbs[0]) == 0
                ? br.GetBit(_segmentProbs[1])
                : br.GetBit(_segmentProbs[2]) + 2);
        }
        else
        {
            mb.Segment = 0;
        }

        if (_useSkipProba)
            mb.Skip = (byte)br.GetBit(_skipProba);

        mb.IsI4x4 = br.GetBit(145) == 0;
        if (!mb.IsI4x4)
        {
            int ymode = br.GetBit(156) != 0
                ? (br.GetBit(128) != 0 ? Vp8Dsp.TmPred : Vp8Dsp.HPred)
                : (br.GetBit(163) != 0 ? Vp8Dsp.VPred : Vp8Dsp.DcPred);
            modes[0] = (byte)ymode;
            top.Fill((byte)ymode);
            _intraLeft[0] = _intraLeft[1] = _intraLeft[2] = _intraLeft[3] = ymode;
        }
        else
        {
            var bmodeProbs = Vp8Tables.BModeProbs;
            for (int y = 0; y < 4; y++)
            {
                int ymode = _intraLeft[y];
                for (int x = 0; x < 4; x++)
                {
                    var prob = bmodeProbs.Slice((top[x] * 10 + ymode) * 9, 9);
                    ymode = br.GetBit(prob[0]) == 0 ? Vp8Dsp.BDcPred
                        : br.GetBit(prob[1]) == 0 ? Vp8Dsp.BTmPred
                        : br.GetBit(prob[2]) == 0 ? Vp8Dsp.BVePred
                        : br.GetBit(prob[3]) == 0
                            ? (br.GetBit(prob[4]) == 0 ? Vp8Dsp.BHePred
                                : br.GetBit(prob[5]) == 0 ? Vp8Dsp.BRdPred : Vp8Dsp.BVrPred)
                            : (br.GetBit(prob[6]) == 0 ? Vp8Dsp.BLdPred
                                : br.GetBit(prob[7]) == 0 ? Vp8Dsp.BVlPred
                                : br.GetBit(prob[8]) == 0 ? Vp8Dsp.BHdPred : Vp8Dsp.BHuPred);
                    top[x] = (byte)ymode;
                }

                top.CopyTo(modes.Slice(4 * y, 4));
                _intraLeft[y] = ymode;
            }
        }

        mb.UvMode = (byte)(br.GetBit(142) == 0 ? Vp8Dsp.DcPred
            : br.GetBit(114) == 0 ? Vp8Dsp.VPred
            : br.GetBit(183) != 0 ? Vp8Dsp.TmPred : Vp8Dsp.HPred);
    }

    private void DecodeMacroblock(ref Vp8BoolDecoder tokens, int mbX)
    {
        ref var mb = ref _mbs[mbX];
        bool skip = _useSkipProba && mb.Skip != 0;
        if (!skip)
        {
            skip = ParseResiduals(ref tokens, mbX, ref mb);
        }
        else
        {
            _nzLeft = mb.NzTop = 0;
            if (!mb.IsI4x4)
                _nzDcLeft = mb.NzDcTop = 0;
            mb.NonZeroY = 0;
            mb.NonZeroUv = 0;
        }

        if (_filterType > 0)
        {
            int at = mb.Segment * 2 + (mb.IsI4x4 ? 1 : 0);
            mb.FilterLimit = (byte)_fLimit[at];
            mb.FilterInnerLevel = (byte)_fInnerLevel[at];
            mb.FilterHevThreshold = (byte)_fHevThreshold[at];
            // Inner edges are filtered for B_PRED macroblocks and for any with coefficients.
            mb.FilterInner = mb.IsI4x4 || !skip;
        }
    }

    /// <summary>Reads the macroblock's coefficients. Returns true when all of them are zero.</summary>
    private bool ParseResiduals(ref Vp8BoolDecoder br, int mbX, ref Macroblock mb)
    {
        var probs = _coeffProbs.AsSpan(0, Vp8Tables.NumTypes * ProbsPerType);
        var dst = _coeffs.AsSpan(384 * mbX, 384);
        dst.Clear();
        int segment = mb.Segment;
        int first;
        int acType;

        if (!mb.IsI4x4)
        {
            // The Y2 block carries the DC of all sixteen luma blocks.
            Span<short> dc = stackalloc short[16];
            dc.Clear();
            int ctx = mb.NzDcTop + _nzDcLeft;
            int nz = GetCoeffs(ref br, probs, 1, ctx, _y2Dc[segment], _y2Ac[segment], 0, dc);
            mb.NzDcTop = (byte)(_nzDcLeft = nz > 0 ? 1 : 0);
            if (nz > 1)
            {
                Vp8Dsp.TransformWht(dc, dst);
            }
            else
            {
                // Only the DC: the inverse WHT reduces to one value for every block.
                short dc0 = (short)((dc[0] + 3) >> 3);
                for (int i = 0; i < 256; i += 16)
                    dst[i] = dc0;
            }

            first = 1;
            acType = 0;
        }
        else
        {
            first = 0;
            acType = 3;
        }

        int y1Dc = _y1Dc[segment], y1Ac = _y1Ac[segment];
        uint tnz = (uint)mb.NzTop & 0x0F;
        uint lnz = (uint)_nzLeft & 0x0F;
        uint nonZeroY = 0;
        int at = 0;
        for (int y = 0; y < 4; y++)
        {
            int l = (int)(lnz & 1);
            uint nzCoeffs = 0;
            for (int x = 0; x < 4; x++)
            {
                int ctx = l + (int)(tnz & 1);
                var block = dst.Slice(at, 16);
                int nz = GetCoeffs(ref br, probs, acType, ctx, y1Dc, y1Ac, first, block);
                l = nz > first ? 1 : 0;
                tnz = (tnz >> 1) | ((uint)l << 7);
                nzCoeffs = NzCodeBits(nzCoeffs, nz, block[0] != 0);
                at += 16;
            }

            tnz >>= 4;
            lnz = (lnz >> 1) | ((uint)l << 7);
            nonZeroY = (nonZeroY << 8) | nzCoeffs;
        }

        uint outTnz = tnz;
        uint outLnz = lnz >> 4;
        uint nonZeroUv = 0;
        int uvDc = _uvDc[segment], uvAc = _uvAc[segment];
        for (int ch = 0; ch < 4; ch += 2)
        {
            uint nzCoeffs = 0;
            tnz = (uint)mb.NzTop >> (4 + ch);
            lnz = (uint)_nzLeft >> (4 + ch);
            for (int y = 0; y < 2; y++)
            {
                int l = (int)(lnz & 1);
                for (int x = 0; x < 2; x++)
                {
                    int ctx = l + (int)(tnz & 1);
                    var block = dst.Slice(at, 16);
                    int nz = GetCoeffs(ref br, probs, 2, ctx, uvDc, uvAc, 0, block);
                    l = nz > 0 ? 1 : 0;
                    tnz = (tnz >> 1) | ((uint)l << 3);
                    nzCoeffs = NzCodeBits(nzCoeffs, nz, block[0] != 0);
                    at += 16;
                }

                tnz >>= 2;
                lnz = (lnz >> 1) | ((uint)l << 5);
            }

            nonZeroUv |= nzCoeffs << (4 * ch);
            outTnz |= (tnz << 4) << ch;
            outLnz |= (lnz & 0xF0) << ch;
        }

        mb.NzTop = (byte)outTnz;
        _nzLeft = (byte)outLnz;
        mb.NonZeroY = nonZeroY;
        mb.NonZeroUv = nonZeroUv;
        return (nonZeroY | nonZeroUv) == 0;
    }

    // Two bits per block for the transform choice: 0 none, 1 DC only, 2 first three, 3 any.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint NzCodeBits(uint nzCoeffs, int nz, bool dcNonZero) =>
        (nzCoeffs << 2) | (nz > 3 ? 3u : nz > 1 ? 2u : dcNonZero ? 1u : 0u);

    /// <summary>
    /// Reads one block's tokens from position <paramref name="n"/>, dequantising into zigzag
    /// positions of <paramref name="output"/>. Returns one past the last non-zero position.
    /// </summary>
    private static int GetCoeffs(ref Vp8BoolDecoder br, scoped ReadOnlySpan<byte> probs, int type, int ctx, int dcQ, int acQ, int n, scoped Span<short> output)
    {
        var zigzag = Vp8Tables.Zigzag;
        int typeBase = type * ProbsPerType;
        int p = typeBase + n * ProbsPerPosition + ctx * Vp8Tables.NumProbas;
        for (; n < 16; n++)
        {
            if (br.GetBit(probs[p]) == 0)
                return n;   // end of block

            while (br.GetBit(probs[p + 1]) == 0)
            {
                // A zero coefficient, which is never followed by end of block.
                p = typeBase + ++n * ProbsPerPosition;
                if (n == 16)
                    return 16;
            }

            int next = typeBase + (n + 1) * ProbsPerPosition;
            int v;
            if (br.GetBit(probs[p + 2]) == 0)
            {
                v = 1;
                p = next + Vp8Tables.NumProbas;
            }
            else
            {
                v = GetLargeValue(ref br, probs, p);
                p = next + 2 * Vp8Tables.NumProbas;
            }

            output[zigzag[n]] = (short)(br.GetSigned(v) * (n > 0 ? acQ : dcQ));
        }

        return 16;
    }

    // Token values 2 and up, RFC 6386 section 13.2.
    private static int GetLargeValue(ref Vp8BoolDecoder br, scoped ReadOnlySpan<byte> probs, int p)
    {
        int v;
        if (br.GetBit(probs[p + 3]) == 0)
        {
            v = br.GetBit(probs[p + 4]) == 0 ? 2 : 3 + br.GetBit(probs[p + 5]);
        }
        else if (br.GetBit(probs[p + 6]) == 0)
        {
            if (br.GetBit(probs[p + 7]) == 0)
            {
                v = 5 + br.GetBit(159);
            }
            else
            {
                v = 7 + 2 * br.GetBit(165);
                v += br.GetBit(145);
            }
        }
        else
        {
            int bit1 = br.GetBit(probs[p + 8]);
            int bit0 = br.GetBit(probs[p + 9 + bit1]);
            int cat = 2 * bit1 + bit0;
            var tab = cat switch { 0 => Vp8Tables.Cat3, 1 => Vp8Tables.Cat4, 2 => Vp8Tables.Cat5, _ => Vp8Tables.Cat6 };
            v = 0;
            foreach (byte prob in tab)
                v += v + br.GetBit(prob);
            v += 3 + (8 << cat);
        }

        return v;
    }

    // ------------------------------------------------------------------------------------- reconstruction

    private static int CheckMode(int mbX, int mbY, int mode)
    {
        if (mode != Vp8Dsp.DcPred)
            return mode;
        if (mbX == 0)
            return mbY == 0 ? Vp8Dsp.DcPredNoTopLeft : Vp8Dsp.DcPredNoLeft;
        return mbY == 0 ? Vp8Dsp.DcPredNoTop : Vp8Dsp.DcPred;
    }

    private void ReconstructRow(int mbY)
    {
        var work = _work.AsSpan(0, WorkSize);

        // Left border of the first macroblock: 129 (RFC 6386 section 12.2).
        for (int j = 0; j < 16; j++)
            work[YOff + j * Bps - 1] = 129;
        for (int j = 0; j < 8; j++)
        {
            work[UOff + j * Bps - 1] = 129;
            work[VOff + j * Bps - 1] = 129;
        }

        if (mbY > 0)
        {
            work[YOff - 1 - Bps] = work[UOff - 1 - Bps] = work[VOff - 1 - Bps] = 129;
        }
        else
        {
            // Top border of the first row: 127, including the corner and the luma above-right.
            // Nothing writes there for the rest of the row, so once is enough.
            work.Slice(YOff - Bps - 1, 16 + 4 + 1).Fill(127);
            work.Slice(UOff - Bps - 1, 8 + 1).Fill(127);
            work.Slice(VOff - Bps - 1, 8 + 1).Fill(127);
        }

        for (int mbX = 0; mbX < _mbWidth; mbX++)
        {
            ref var mb = ref _mbs[mbX];

            if (mbX > 0)
            {
                // The previous block's right columns become this block's left border. Four at a
                // time, as libwebp does, which also moves the top-left corner.
                for (int j = -1; j < 16; j++)
                    work.Slice(YOff + j * Bps + 12, 4).CopyTo(work[(YOff + j * Bps - 4)..]);
                for (int j = -1; j < 8; j++)
                {
                    work.Slice(UOff + j * Bps + 4, 4).CopyTo(work[(UOff + j * Bps - 4)..]);
                    work.Slice(VOff + j * Bps + 4, 4).CopyTo(work[(VOff + j * Bps - 4)..]);
                }
            }

            int topAt = 32 * mbX;
            var coeffs = _coeffs.AsSpan(384 * mbX, 384);
            uint bits = mb.NonZeroY;

            if (mbY > 0)
            {
                _topSamples.AsSpan(topAt, 16).CopyTo(work[(YOff - Bps)..]);
                _topSamples.AsSpan(topAt + 16, 8).CopyTo(work[(UOff - Bps)..]);
                _topSamples.AsSpan(topAt + 24, 8).CopyTo(work[(VOff - Bps)..]);
            }

            if (mb.IsI4x4)
            {
                int topRight = YOff - Bps + 16;
                if (mbY > 0)
                {
                    if (mbX >= _mbWidth - 1)
                        work.Slice(topRight, 4).Fill(_topSamples[topAt + 15]);   // right edge of the frame
                    else
                        _topSamples.AsSpan(topAt + 32, 4).CopyTo(work[topRight..]);
                }

                // Sub-blocks on the right column below the first use the macroblock's above-right
                // samples too, so copy them down beside those rows.
                for (int r = 1; r <= 3; r++)
                    work.Slice(topRight, 4).CopyTo(work[(topRight + 4 * r * Bps)..]);

                var modes = _modes.AsSpan(16 * mbX, 16);
                for (int n = 0; n < 16; n++, bits <<= 2)
                {
                    int dst = YOff + (n & 3) * 4 + (n >> 2) * 4 * Bps;
                    Vp8Dsp.PredictLuma4(modes[n], work, dst);
                    DoTransform(bits, coeffs.Slice(n * 16), work, dst);
                }
            }
            else
            {
                Vp8Dsp.PredictLuma16(CheckMode(mbX, mbY, _modes[16 * mbX]), work, YOff);
                if (bits != 0)
                {
                    for (int n = 0; n < 16; n++, bits <<= 2)
                        DoTransform(bits, coeffs.Slice(n * 16), work, YOff + (n & 3) * 4 + (n >> 2) * 4 * Bps);
                }
            }

            int uvMode = CheckMode(mbX, mbY, mb.UvMode);
            Vp8Dsp.PredictChroma8(uvMode, work, UOff);
            Vp8Dsp.PredictChroma8(uvMode, work, VOff);
            DoUvTransform(mb.NonZeroUv, coeffs.Slice(16 * 16), work, UOff);
            DoUvTransform(mb.NonZeroUv >> 8, coeffs.Slice(20 * 16), work, VOff);

            // Keep the bottom row as the next macroblock row's top border.
            if (mbY < _mbHeight - 1)
            {
                work.Slice(YOff + 15 * Bps, 16).CopyTo(_topSamples.AsSpan(topAt, 16));
                work.Slice(UOff + 7 * Bps, 8).CopyTo(_topSamples.AsSpan(topAt + 16, 8));
                work.Slice(VOff + 7 * Bps, 8).CopyTo(_topSamples.AsSpan(topAt + 24, 8));
            }

            int yOut = _extraRows * _yStride + mbX * 16;
            int uvOut = (_extraRows / 2) * _uvStride + mbX * 8;
            for (int j = 0; j < 16; j++)
                work.Slice(YOff + j * Bps, 16).CopyTo(_cacheY.AsSpan(yOut + j * _yStride, 16));
            for (int j = 0; j < 8; j++)
            {
                work.Slice(UOff + j * Bps, 8).CopyTo(_cacheU.AsSpan(uvOut + j * _uvStride, 8));
                work.Slice(VOff + j * Bps, 8).CopyTo(_cacheV.AsSpan(uvOut + j * _uvStride, 8));
            }
        }
    }

    private static void DoTransform(uint bits, ReadOnlySpan<short> coeffs, Span<byte> dst, int o)
    {
        switch (bits >> 30)
        {
            case 3:
                Vp8Dsp.Transform(coeffs, dst, o, false);
                break;
            case 2:
                Vp8Dsp.TransformAc3(coeffs, dst, o);
                break;
            case 1:
                Vp8Dsp.TransformDc(coeffs, dst, o);
                break;
        }
    }

    private static void DoUvTransform(uint bits, ReadOnlySpan<short> coeffs, Span<byte> dst, int o)
    {
        if ((bits & 0xFF) == 0)
            return;
        if ((bits & 0xAA) != 0)
            Vp8Dsp.TransformUv(coeffs, dst, o);   // libwebp does not use the AC3 shortcut for chroma
        else
            Vp8Dsp.TransformDcUv(coeffs, dst, o);
    }

    // ------------------------------------------------------------------------------------- filtering and output

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void FilterRow(int mbY)
    {
        int yRow = _extraRows * _yStride;
        int uvRow = (_extraRows / 2) * _uvStride;
        for (int mbX = 0; mbX < _mbWidth; mbX++)
        {
            ref var mb = ref _mbs[mbX];
            int limit = mb.FilterLimit;
            if (limit == 0)
                continue;

            int yAt = yRow + mbX * 16;
            if (_filterType == 1)
            {
                if (mbX > 0)
                    Vp8Dsp.SimpleHFilter16(_cacheY, yAt, _yStride, limit + 4);
                if (mb.FilterInner)
                    Vp8Dsp.SimpleHFilter16Inner(_cacheY, yAt, _yStride, limit);
                if (mbY > 0)
                    Vp8Dsp.SimpleVFilter16(_cacheY, yAt, _yStride, limit + 4);
                if (mb.FilterInner)
                    Vp8Dsp.SimpleVFilter16Inner(_cacheY, yAt, _yStride, limit);
            }
            else if (_vectorised)
            {
                int uvAt = uvRow + mbX * 8;
                int inner = mb.FilterInnerLevel;
                int hev = mb.FilterHevThreshold;
                if (mbX > 0)
                {
                    Vp8LoopFilterVector.HFilter16(_cacheY, yAt, _yStride, limit + 4, inner, hev);
                    Vp8LoopFilterVector.HFilter8(_cacheU, _cacheV, uvAt, _uvStride, limit + 4, inner, hev);
                }

                if (mb.FilterInner)
                {
                    Vp8LoopFilterVector.HFilter16Inner(_cacheY, yAt, _yStride, limit, inner, hev);
                    Vp8LoopFilterVector.HFilter8Inner(_cacheU, _cacheV, uvAt, _uvStride, limit, inner, hev);
                }

                if (mbY > 0)
                {
                    Vp8LoopFilterVector.VFilter16(_cacheY, yAt, _yStride, limit + 4, inner, hev);
                    Vp8LoopFilterVector.VFilter8(_cacheU, _cacheV, uvAt, _uvStride, limit + 4, inner, hev);
                }

                if (mb.FilterInner)
                {
                    Vp8LoopFilterVector.VFilter16Inner(_cacheY, yAt, _yStride, limit, inner, hev);
                    Vp8LoopFilterVector.VFilter8Inner(_cacheU, _cacheV, uvAt, _uvStride, limit, inner, hev);
                }
            }
            else
            {
                int uvAt = uvRow + mbX * 8;
                int inner = mb.FilterInnerLevel;
                int hev = mb.FilterHevThreshold;
                if (mbX > 0)
                {
                    Vp8Dsp.HFilter16(_cacheY, yAt, _yStride, limit + 4, inner, hev);
                    Vp8Dsp.HFilter8(_cacheU, _cacheV, uvAt, _uvStride, limit + 4, inner, hev);
                }

                if (mb.FilterInner)
                {
                    Vp8Dsp.HFilter16Inner(_cacheY, yAt, _yStride, limit, inner, hev);
                    Vp8Dsp.HFilter8Inner(_cacheU, _cacheV, uvAt, _uvStride, limit, inner, hev);
                }

                if (mbY > 0)
                {
                    Vp8Dsp.VFilter16(_cacheY, yAt, _yStride, limit + 4, inner, hev);
                    Vp8Dsp.VFilter8(_cacheU, _cacheV, uvAt, _uvStride, limit + 4, inner, hev);
                }

                if (mb.FilterInner)
                {
                    Vp8Dsp.VFilter16Inner(_cacheY, yAt, _yStride, limit, inner, hev);
                    Vp8Dsp.VFilter8Inner(_cacheU, _cacheV, uvAt, _uvStride, limit, inner, hev);
                }
            }
        }
    }

    /// <summary>
    /// Filters the row just reconstructed and releases every row the filter can no longer change
    /// to the upsampler. The last few rows wait in the cache for the next macroblock row, whose
    /// top edge filtering still changes them.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void FinishRow(int mbY, Span<byte> rgb)
    {
        int extra = _extraRows;
        bool isFirstRow = mbY == 0;
        bool isLastRow = mbY >= _mbHeight - 1;

        if (_filterType > 0)
            FilterRow(mbY);

        int yStart = 16 * mbY;
        int yEnd = 16 * (mbY + 1);
        int yAt, uvAt;
        if (!isFirstRow)
        {
            yStart -= extra;
            yAt = 0;
            uvAt = 0;
        }
        else
        {
            yAt = extra * _yStride;
            uvAt = (extra / 2) * _uvStride;
        }

        if (!isLastRow)
            yEnd -= extra;
        if (yEnd > _height)
            yEnd = _height;

        if (yStart < yEnd)
            EmitFancyRgb(yAt, uvAt, yStart, yEnd, rgb);

        if (!isLastRow && extra > 0)
        {
            // Move the held back rows up into the area above the next macroblock row.
            _cacheY.AsSpan(16 * _yStride, extra * _yStride).CopyTo(_cacheY);
            _cacheU.AsSpan(8 * _uvStride, extra / 2 * _uvStride).CopyTo(_cacheU);
            _cacheV.AsSpan(8 * _uvStride, extra / 2 * _uvStride).CopyTo(_cacheV);
        }
    }

    /// <summary>
    /// Converts rows [<paramref name="yStart"/>, <paramref name="yEnd"/>) to RGB, libwebp's
    /// EmitFancyRGB. Output rows come in pairs that straddle a chroma row boundary, so the last row
    /// of one call is finished at the start of the next, from a saved copy of its samples.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EmitFancyRgb(int yAt, int uvAt, int yStart, int yEnd, Span<byte> rgb)
    {
        int width = _width;
        int uvWidth = (width + 1) >> 1;
        int rgbStride = 3 * width;
        var cacheY = _cacheY.AsSpan();
        var cacheU = _cacheU.AsSpan();
        var cacheV = _cacheV.AsSpan();
        var savedY = _upsampleRows.AsSpan(0, width);
        var savedU = _upsampleRows.AsSpan(width, uvWidth);
        var savedV = _upsampleRows.AsSpan(width + uvWidth, uvWidth);

        int dst = yStart * rgbStride;
        int curY = yAt, curU = uvAt, curV = uvAt;
        int y = yStart;

        if (y == 0)
        {
            // The first row mirrors the chroma above the image.
            Vp8Yuv.UpsampleLinePair(cacheY[curY..], default, cacheU[curU..], cacheV[curV..], cacheU[curU..], cacheV[curV..],
                rgb[dst..], default, width, _vectorised);
        }
        else
        {
            Vp8Yuv.UpsampleLinePair(savedY, cacheY[curY..], savedU, savedV, cacheU[curU..], cacheV[curV..],
                rgb[(dst - rgbStride)..], rgb[dst..], width, _vectorised);
        }

        for (; y + 2 < yEnd; y += 2)
        {
            int topU = curU, topV = curV;
            curU += _uvStride;
            curV += _uvStride;
            dst += 2 * rgbStride;
            curY += 2 * _yStride;
            Vp8Yuv.UpsampleLinePair(cacheY[(curY - _yStride)..], cacheY[curY..], cacheU[topU..], cacheV[topV..], cacheU[curU..], cacheV[curV..],
                rgb[(dst - rgbStride)..], rgb[dst..], width, _vectorised);
        }

        curY += _yStride;
        if (yEnd < _height)
        {
            // Keep the unfinished row for the next call.
            cacheY.Slice(curY, width).CopyTo(savedY);
            cacheU.Slice(curU, uvWidth).CopyTo(savedU);
            cacheV.Slice(curV, uvWidth).CopyTo(savedV);
        }
        else if ((yEnd & 1) == 0)
        {
            // The last row of an even height image mirrors the chroma below it.
            Vp8Yuv.UpsampleLinePair(cacheY[curY..], default, cacheU[curU..], cacheV[curV..], cacheU[curU..], cacheV[curV..],
                rgb[(dst + rgbStride)..], default, width, _vectorised);
        }
    }

    public void Dispose()
    {
        Return(ref _coeffProbs);
        Return(ref _modes);
        Return(ref _intraTop);
        Return(ref _topSamples);
        Return(ref _work);
        Return(ref _cacheY);
        Return(ref _cacheU);
        Return(ref _cacheV);
        Return(ref _upsampleRows);
        if (_coeffs.Length > 0)
            ArrayPool<short>.Shared.Return(_coeffs);
        if (_mbs.Length > 0)
            ArrayPool<Macroblock>.Shared.Return(_mbs);
        _coeffs = [];
        _mbs = [];
    }

    private static void Return(ref byte[] array)
    {
        if (array.Length > 0)
            ArrayPool<byte>.Shared.Return(array);
        array = [];
    }

    /// <summary>Per-macroblock state for the row being decoded, and the context it leaves below.</summary>
    private struct Macroblock
    {
        public bool IsI4x4;
        public byte UvMode;
        public byte Skip;
        public byte Segment;
        public uint NonZeroY;    // 2 bits per luma block, first block in the top bits
        public uint NonZeroUv;   // 2 bits per chroma block, U in bits 0-7, V in bits 8-15
        public byte NzTop;       // non-zero flags of the bottom blocks, read by the row below
        public byte NzDcTop;
        public byte FilterLimit;
        public byte FilterInnerLevel;
        public byte FilterHevThreshold;
        public bool FilterInner;
    }

    [InlineArray(4)]
    private struct Int4
    {
        private int _element;
    }

    [InlineArray(MaxPartitions)]
    private struct Int8
    {
        private int _element;
    }

    [InlineArray(MaxPartitions)]
    private struct PartitionStates
    {
        private Vp8BoolDecoderState _element;
    }
}
