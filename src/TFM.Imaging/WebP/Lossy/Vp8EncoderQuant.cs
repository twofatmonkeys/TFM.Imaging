// Ported from libwebp 1.6.0 src/enc/quant_enc.c (the RD_OPT_BASIC path: no trellis) and the mode
// cost functions of src/enc/cost_enc.c (VP8GetCostLuma16, VP8GetCostLuma4, VP8GetCostUV).
// Copyright 2011 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// Quantisation and mode decision: the quantiser and filter strength of each segment from the
/// quality, and for each macroblock the intra 16x16, intra 4x4 and chroma modes with the lowest
/// rate-distortion score, reconstructed as the decoder will reconstruct them.
/// </summary>
internal sealed partial class Vp8Encoder
{
    private const int MidAlpha = 64;
    private const int MinAlpha = 30;
    private const int MaxAlphaDq = 100;
    private const double SnsToDq = 0.9;
    private const int MaxDqUv = 6;
    private const int MinDqUv = -4;
    private const int FStrengthCutoff = 2;

    private const int FlatnessLimitI16 = 0;
    private const int FlatnessLimitI4 = 3;
    private const int FlatnessLimitUv = 2;
    private const int FlatnessPenalty = 140;
    private const int RdDistoMult = 256;
    private const long MaxCost = 0x7fffffffffffffL;

    // Rounding biases by [luma AC, luma DC (Y2), chroma][DC, AC], and the sharpening of luma AC.
    private static ReadOnlySpan<byte> BiasMatrices => [96, 110, 96, 108, 110, 115];
    private static ReadOnlySpan<byte> FreqSharpening => [0, 30, 60, 90, 30, 60, 90, 90, 60, 90, 90, 90, 90, 90, 90, 90];
    private const int SharpenBits = 11;

    // ---------------------------------------------------------------- segment parameters

    /// <summary>The quality mapped to a compression factor, jpeg-like around 75 (QualityToCompression).</summary>
    private static double QualityToCompression(double c)
    {
        double linearC = c < 0.75 ? c * (2.0 / 3.0) : 2.0 * c - 1.0;
        // The file size scales roughly as quantiser^3, hence the cube root.
        return Math.Pow(linearC, 1 / 3.0);
    }

    /// <summary>
    /// Sets each segment's quantiser from the quality and its susceptibility, the chroma deltas,
    /// the filter strengths and the quantisation matrices (VP8SetSegmentParams). The double
    /// precision pow() here is libwebp's; it is the one floating point step that reaches the output.
    /// </summary>
    private void SetSegmentParams(float quality)
    {
        int numSegments = _numSegments;
        double amp = SnsToDq * SnsStrength / 100.0 / 128.0;
        double q = quality / 100.0;
        double cBase = QualityToCompression(q);
        for (int i = 0; i < numSegments; i++)
        {
            // Denser segments (higher alpha) are quantised more.
            double expn = 1.0 - amp * _dqm[i].Alpha;
            double c = Math.Pow(cBase, expn);
            int quant = (int)(127.0 * (1.0 - c));
            _dqm[i].Quant = Math.Clamp(quant, 0, 127);
        }

        // Only indicative in the bitstream, except with a single segment.
        _baseQuant = _dqm[0].Quant;
        for (int i = numSegments; i < NumMbSegments; i++)
            _dqm[i].Quant = _baseQuant;

        // uv_alpha is around 60, usefully from 30 (bad) to 100 (fine to quantise chroma more).
        int dqUvAc = (_uvAlpha - MidAlpha) * (MaxDqUv - MinDqUv) / (MaxAlphaDq - MinAlpha);
        dqUvAc = dqUvAc * SnsStrength / 100;
        _dqUvAc = Math.Clamp(dqUvAc, MinDqUv, MaxDqUv);
        // Chroma DC is quantised a little finer: flat chroma blocks show at high quantisers.
        _dqUvDc = Math.Clamp(-4 * SnsStrength / 100, -15, 15);

        SetupFilterStrength();
        if (numSegments > 1)
            SimplifySegments();
        SetupMatrices();
    }

    private void SetupFilterStrength()
    {
        // level0 is in [0, 500]; a filter strength of 50 is mid-filtering.
        const int level0 = 5 * FilterStrength;
        var ac = Vp8Tables.AcTable;
        for (int i = 0; i < NumMbSegments; i++)
        {
            var m = _dqm[i];
            // Filter for the quantisation of the AC coefficients.
            int qstep = ac[Math.Clamp(m.Quant, 0, 127)] >> 2;
            int baseStrength = FilterStrengthFromDelta(_filterHeaderSharpness, qstep);
            // Segments of lower complexity (beta) are filtered less.
            int f = baseStrength * level0 / (256 + m.Beta);
            m.FStrength = f < FStrengthCutoff ? 0 : f > 63 ? 63 : f;
        }

        _filterLevel = _dqm[0].FStrength;
        _filterSimple = FilterType == 0;
        _filterHeaderSharpness = FilterSharpness;
    }

    private static int FilterStrengthFromDelta(int sharpness, int delta) =>
        Vp8EncoderTables.LevelsFromDelta[sharpness * 64 + (delta < 64 ? delta : 63)];

    /// <summary>Merges segments that ended up with the same quantiser and filter strength.</summary>
    private void SimplifySegments()
    {
        Span<int> map = [0, 1, 2, 3];
        int numSegments = Math.Min(_numSegments, NumMbSegments);
        int numFinal = 1;
        for (int s1 = 1; s1 < numSegments; s1++)
        {
            var seg1 = _dqm[s1];
            bool found = false;
            int s2;
            for (s2 = 0; s2 < numFinal; s2++)
            {
                if (seg1.Quant == _dqm[s2].Quant && seg1.FStrength == _dqm[s2].FStrength)
                {
                    found = true;
                    break;
                }
            }

            map[s1] = s2;
            if (!found)
            {
                if (numFinal != s1)
                    _dqm[numFinal].CopyFrom(_dqm[s1]);
                numFinal++;
            }
        }

        if (numFinal < numSegments)
        {
            int mbCount = _mbW * _mbH;
            for (int i = 0; i < mbCount; i++)
                _mbInfo[i].Segment = (byte)map[_mbInfo[i].Segment];
            _numSegments = numFinal;
            // Replicate the last segment's parameters into the unused ones.
            for (int i = numFinal; i < numSegments; i++)
                _dqm[i].CopyFrom(_dqm[numFinal - 1]);
        }
    }

    // Fills the matrix from q[0] and q[1]; returns the average quantiser (ExpandMatrix).
    internal static int ExpandMatrix(Vp8Matrix m, int type)
    {
        for (int i = 0; i < 2; i++)
        {
            int bias = BiasMatrices[2 * type + (i > 0 ? 1 : 0)];
            m.IQ[i] = (ushort)((1 << Vp8EncoderDsp.QFix) / m.Q[i]);
            m.Bias[i] = (uint)(bias << (Vp8EncoderDsp.QFix - 8));
            // The exact value below which QuantDiv gives zero.
            m.ZThresh[i] = (uint)(((1 << Vp8EncoderDsp.QFix) - 1 - (int)m.Bias[i]) / m.IQ[i]);
        }

        for (int i = 2; i < 16; i++)
        {
            m.Q[i] = m.Q[1];
            m.IQ[i] = m.IQ[1];
            m.Bias[i] = m.Bias[1];
            m.ZThresh[i] = m.ZThresh[1];
        }

        int sum = 0;
        for (int i = 0; i < 16; i++)
        {
            m.Sharpen[i] = type == 0 ? (ushort)((FreqSharpening[i] * m.Q[i]) >> SharpenBits) : (ushort)0;
            sum += m.Q[i];
        }

        return (sum + 8) >> 4;
    }

    private void SetupMatrices()
    {
        // Texture distortion is weighed by the SNS strength only from method 4; below, the
        // lambda is the minimum, 1.
        int tlambdaScale = _method >= 4 ? SnsStrength : 0;
        var dc = Vp8Tables.DcTable;
        var ac = Vp8Tables.AcTable;
        var ac2 = Vp8EncoderTables.AcTable2;
        for (int i = 0; i < _numSegments; i++)
        {
            var m = _dqm[i];
            int q = m.Quant;
            // dq_y1_dc, dq_y2_dc and dq_y2_ac are always 0 in libwebp.
            m.Y1.Q[0] = dc[Math.Clamp(q, 0, 127)];
            m.Y1.Q[1] = ac[Math.Clamp(q, 0, 127)];
            m.Y2.Q[0] = (ushort)(dc[Math.Clamp(q, 0, 127)] * 2);
            m.Y2.Q[1] = ac2[Math.Clamp(q, 0, 127)];
            m.Uv.Q[0] = dc[Math.Clamp(q + _dqUvDc, 0, 117)];
            m.Uv.Q[1] = ac[Math.Clamp(q + _dqUvAc, 0, 127)];

            int qI4 = ExpandMatrix(m.Y1, 0);
            int qI16 = ExpandMatrix(m.Y2, 1);
            int qUv = ExpandMatrix(m.Uv, 2);

            // None of these may be below 1.
            m.LambdaI4 = Math.Max(1, (3 * qI4 * qI4) >> 7);
            m.LambdaI16 = Math.Max(1, 3 * qI16 * qI16);
            m.LambdaUv = Math.Max(1, (3 * qUv * qUv) >> 6);
            m.LambdaMode = Math.Max(1, (1 * qI4 * qI4) >> 7);
            m.TLambda = Math.Max(1, (tlambdaScale * qI4) >> 5);

            m.MinDisto = 20 * m.Y1.Q[0];   // quantisation aware minimum distortion
            m.MaxEdge = 0;
        }
    }

    /// <summary>Segment tree probabilities from the macroblock counts (SetSegmentProbas).</summary>
    private void SetSegmentProbas()
    {
        Span<int> p = stackalloc int[NumMbSegments];
        p.Clear();
        int mbCount = _mbW * _mbH;
        for (int n = 0; n < mbCount; n++)
            p[_mbInfo[n].Segment]++;

        if (_numSegments > 1)
        {
            _segmentProbas[0] = GetProba(p[0] + p[1], p[2] + p[3]);
            _segmentProbas[1] = GetProba(p[0], p[1]);
            _segmentProbas[2] = GetProba(p[2], p[3]);

            _updateMap = _segmentProbas[0] != 255 || _segmentProbas[1] != 255 || _segmentProbas[2] != 255;
            if (!_updateMap)
            {
                for (int n = 0; n < mbCount; n++)
                    _mbInfo[n].Segment = 0;
            }

            int c0 = Vp8EncoderProba.BitCost(0, _segmentProbas[0]), c1 = Vp8EncoderProba.BitCost(1, _segmentProbas[0]);
            _segmentHeaderSize =
                p[0] * (c0 + Vp8EncoderProba.BitCost(0, _segmentProbas[1])) +
                p[1] * (c0 + Vp8EncoderProba.BitCost(1, _segmentProbas[1])) +
                p[2] * (c1 + Vp8EncoderProba.BitCost(0, _segmentProbas[2])) +
                p[3] * (c1 + Vp8EncoderProba.BitCost(1, _segmentProbas[2]));
        }
        else
        {
            _updateMap = false;
            _segmentHeaderSize = 0;
        }
    }

    private static byte GetProba(int a, int b)
    {
        int total = a + b;
        return (byte)(total == 0 ? 255 : (255 * a + total / 2) / total);
    }

    // ---------------------------------------------------------------- mode decision

    private static void SetRdScore(int lambda, ModeScore rd) => rd.Score = (rd.R + rd.H) * lambda + RdDistoMult * (rd.D + rd.SD);

    private static int Mult8B(int a, int b) => (a * b + 128) >> 8;

    // Mode scores of the current macroblock, reused: the result, the 16x16 candidate, the 4x4 total
    // and the chroma candidate.
    private readonly ModeScore _rd = new();
    private readonly ModeScore _rdI16Tmp = new();
    private readonly ModeScore _rdI4Best = new();
    private readonly ModeScore _rdUv = new();
    private readonly short[] _tmpCoeffs = new short[16 * 16];
    private readonly short[] _dcTmp = new short[16];
    private readonly short[] _tmpLevels = new short[16];

    /// <summary>
    /// Chooses the macroblock's modes and levels and reconstructs it into the kept output buffer.
    /// Returns true when every level is zero (VP8Decimate at RD_OPT_BASIC).
    /// </summary>
    private bool Decimate(ModeScore rd)
    {
        rd.InitScore();

        // The 16x16 and chroma predictions can be made now; the 4x4 ones are made as blocks are done.
        MakeLuma16Preds();
        MakeChroma8Preds();

        PickBestIntra16(rd);
        PickBestIntra4(rd);
        PickBestUv(rd);

        bool skipped = rd.Nz == 0;
        _mbInfo[_mb].Skip = skipped;
        return skipped;
    }

    private void SwapOut() => (_outOff, _out2Off) = (_out2Off, _outOff);

    private int ReconstructIntra16(ModeScore rd, int yuvOut, int mode)
    {
        var m = _dqm[_mbInfo[_mb].Segment];
        int reference = POff + Vp8EncoderDsp.I16ModeOffsets[mode];
        int src = InOff + YOff;
        var scan = Vp8EncoderDsp.Scan;
        var tmp = _tmpCoeffs.AsSpan();
        int nz = 0;

        for (int n = 0; n < 16; n += 2)
            Vp8EncoderDsp.FTransform2(_yuv, src + scan[n], _yuv, reference + scan[n], tmp[(16 * n)..]);
        Vp8EncoderDsp.FTransformWht(tmp, _dcTmp);
        nz |= (Vp8EncoderDsp.QuantizeBlock(_dcTmp, rd.YDcLevels, m.Y2) ? 1 : 0) << 24;

        for (int n = 0; n < 16; n += 2)
        {
            // The DCs travel in the Y2 block: zero them so the AC blocks quantise from position 1.
            tmp[16 * n] = tmp[16 * (n + 1)] = 0;
            nz |= Vp8EncoderDsp.Quantize2Blocks(tmp[(16 * n)..], rd.YAcLevels.AsSpan(16 * n), m.Y1) << n;
        }

        // Transform back.
        Vp8Dsp.TransformWht(_dcTmp, tmp);
        for (int n = 0; n < 16; n += 2)
            Vp8EncoderDsp.ITransform(_yuv, reference + scan[n], tmp[(16 * n)..], _yuv, yuvOut + scan[n], true);

        return nz;
    }

    private bool ReconstructIntra4(Span<short> levels, int src, int yuvOut, int mode)
    {
        var m = _dqm[_mbInfo[_mb].Segment];
        int reference = POff + Vp8EncoderDsp.I4ModeOffsets[mode];
        Span<short> tmp = stackalloc short[16];
        Vp8EncoderDsp.FTransform(_yuv, src, _yuv, reference, tmp);
        bool nz = Vp8EncoderDsp.QuantizeBlock(tmp, levels, m.Y1);
        Vp8EncoderDsp.ITransform(_yuv, reference, tmp, _yuv, yuvOut, false);
        return nz;
    }

    private int ReconstructUv(ModeScore rd, int yuvOut, int mode)
    {
        var m = _dqm[_mbInfo[_mb].Segment];
        int reference = POff + Vp8EncoderDsp.UvModeOffsets[mode];
        int src = InOff + UOff;
        var scan = Vp8EncoderDsp.Scan[16..];
        Span<short> tmp = stackalloc short[8 * 16];
        int nz = 0;

        for (int n = 0; n < 8; n += 2)
            Vp8EncoderDsp.FTransform2(_yuv, src + scan[n], _yuv, reference + scan[n], tmp[(16 * n)..]);
        if (_useErrorDiffusion)
            CorrectDcValues(m.Uv, tmp, rd);

        for (int n = 0; n < 8; n += 2)
            nz |= Vp8EncoderDsp.Quantize2Blocks(tmp[(16 * n)..], rd.UvLevels.AsSpan(16 * n), m.Uv) << n;

        for (int n = 0; n < 8; n += 2)
            Vp8EncoderDsp.ITransform(_yuv, reference + scan[n], tmp[(16 * n)..], _yuv, yuvOut + scan[n], true);

        return nz << 16;
    }

    // ---------------------------------------------------------------- chroma DC error diffusion

    // Quantises a DC and returns the error, halved to fit a signed byte (QuantizeSingle, DSCALE 1).
    private static int QuantizeSingle(ref short v, Vp8Matrix m)
    {
        int value = v;
        bool sign = value < 0;
        if (sign)
            value = -value;
        if (value > (int)m.ZThresh[0])
        {
            int qv = Vp8EncoderDsp.QuantDiv((uint)value, m.IQ[0], m.Bias[0]) * m.Q[0];
            int err = value - qv;
            v = (short)(sign ? -qv : qv);
            return (sign ? -err : err) >> 1;
        }

        v = 0;
        return (sign ? -value : value) >> 1;
    }

    /// <summary>
    /// Adds the quantisation error of the neighbouring chroma DCs to each DC before quantising it:
    /// 7/16 from the block above and 8/16 from the block to the left (CorrectDCValues).
    /// </summary>
    private void CorrectDcValues(Vp8Matrix m, Span<short> tmp, ModeScore rd)
    {
        const int c1 = 7, c2 = 8, shift = 4 - 1;
        for (int ch = 0; ch <= 1; ch++)
        {
            int top = 4 * _x + 2 * ch;
            int left = 2 * ch;
            var c = tmp[(ch * 4 * 16)..];
            c[0] += (short)((c1 * _topDerr[top] + c2 * _leftDerr[left]) >> shift);
            int err0 = QuantizeSingle(ref c[0], m);
            c[16] += (short)((c1 * _topDerr[top + 1] + c2 * err0) >> shift);
            int err1 = QuantizeSingle(ref c[16], m);
            c[32] += (short)((c1 * err0 + c2 * _leftDerr[left + 1]) >> shift);
            int err2 = QuantizeSingle(ref c[32], m);
            c[48] += (short)((c1 * err1 + c2 * err2) >> shift);
            int err3 = QuantizeSingle(ref c[48], m);
            rd.Derr[3 * ch + 0] = (sbyte)err1;
            rd.Derr[3 * ch + 1] = (sbyte)err2;
            rd.Derr[3 * ch + 2] = (sbyte)err3;
        }
    }

    private void StoreDiffusionErrors(ModeScore rd)
    {
        for (int ch = 0; ch <= 1; ch++)
        {
            int top = 4 * _x + 2 * ch;
            int left = 2 * ch;
            _leftDerr[left] = rd.Derr[3 * ch + 0];                       // err1
            _leftDerr[left + 1] = (sbyte)((3 * rd.Derr[3 * ch + 2]) >> 2);  // 3/4 of err3
            _topDerr[top] = rd.Derr[3 * ch + 1];                          // err2
            _topDerr[top + 1] = (sbyte)(rd.Derr[3 * ch + 2] - _leftDerr[left + 1]);   // 1/4 of err3
        }
    }

    // ---------------------------------------------------------------- picking modes

    private void PickBestIntra16(ModeScore rd)
    {
        const int numBlocks = 16;
        var m = _dqm[_mbInfo[_mb].Segment];
        int lambda = m.LambdaI16;
        int tlambda = m.TLambda;
        int src = InOff + YOff;
        var rdCur = _rdI16Tmp;
        var rdBest = rd;
        bool isFlat = Vp8EncoderDsp.IsFlatSource16(_yuv, src);

        rd.ModeI16 = -1;
        for (int mode = 0; mode < 4; mode++)
        {
            int tmpDst = _out2Off + YOff;   // scratch buffer
            rdCur.ModeI16 = mode;
            rdCur.Nz = (uint)ReconstructIntra16(rdCur, tmpDst, mode);

            rdCur.D = Vp8EncoderDsp.Sse(_yuv, src, _yuv, tmpDst, 16, 16);
            rdCur.SD = tlambda != 0 ? Mult8B(tlambda, Vp8EncoderDsp.TDisto16x16(_yuv, src, _yuv, tmpDst, Vp8EncoderDsp.WeightY)) : 0;
            rdCur.H = Vp8EncoderTables.FixedCostsI16[mode];
            rdCur.R = GetCostLuma16(rdCur);
            if (isFlat)
            {
                // Refine the first impression, which was in pixel space.
                isFlat = Vp8EncoderDsp.IsFlat(rdCur.YAcLevels, numBlocks, FlatnessLimitI16);
                if (isFlat)
                {
                    // A very flat block: insist on very low distortion.
                    rdCur.D *= 2;
                    rdCur.SD *= 2;
                }
            }

            SetRdScore(lambda, rdCur);
            if (mode == 0 || rdCur.Score < rdBest.Score)
            {
                (rdCur, rdBest) = (rdBest, rdCur);
                SwapOut();
            }
        }

        if (rdBest != rd)
            rd.CopyAllFrom(rdBest);
        SetRdScore(m.LambdaMode, rd);   // the score the mode decision compares
        SetIntra16Mode(rd.ModeI16);

        // A blocky macroblock (only DCs non-zero) with fairly high distortion: keep its largest DC
        // step, so the filter strength can later be raised to smooth such blocks.
        if ((rd.Nz & 0x100ffff) == 0x1000000 && rd.D > m.MinDisto)
            StoreMaxDelta(m, rd.YDcLevels);
    }

    private static void StoreMaxDelta(SegmentInfo m, ReadOnlySpan<short> dcs)
    {
        // The first three AC coefficients give the average step between the 4x4 blocks.
        int v0 = Math.Abs((int)dcs[1]);
        int v1 = Math.Abs((int)dcs[2]);
        int v2 = Math.Abs((int)dcs[4]);
        int maxV = v1 > v0 ? v1 : v0;
        maxV = v2 > maxV ? v2 : maxV;
        if (maxV > m.MaxEdge)
            m.MaxEdge = maxV;
    }

    // The 4x4 mode costs given the modes of the blocks above and to the left (GetCostModeI4).
    private int GetCostModeI4Offset(ReadOnlySpan<byte> modes)
    {
        int x = _i4 & 3, y = _i4 >> 2;
        int left = x == 0 ? _preds[_predsAt + y * _predsW - 1] : modes[_i4 - 1];
        int top = y == 0 ? _preds[_predsAt - _predsW + x] : modes[_i4 - 4];
        return (top * 10 + left) * 10;
    }

    /// <summary>Tries intra 4x4 against the intra 16x16 result in <paramref name="rd"/>; true if it wins.</summary>
    private bool PickBestIntra4(ModeScore rd)
    {
        var m = _dqm[_mbInfo[_mb].Segment];
        int lambda = m.LambdaI4;
        int tlambda = m.TLambda;
        int src0 = InOff + YOff;
        int bestBlocks = _out2Off + YOff;
        int totalHeaderBits = 0;
        var rdBest = _rdI4Best;
        var tmpLevels = _tmpLevels.AsSpan();
        var costs = Vp8EncoderTables.FixedCostsI4;
        var scan = Vp8EncoderDsp.Scan;

        if (_maxI4HeaderBits == 0)
            return false;

        rdBest.InitScore();
        rdBest.H = 211;   // VP8BitCost(0, 145): the cost of choosing intra 4x4
        SetRdScore(m.LambdaMode, rdBest);
        StartI4();
        do
        {
            const int numBlocks = 1;
            int src = src0 + scan[_i4];
            int modeCosts = GetCostModeI4Offset(rd.ModesI4);
            int bestBlock = bestBlocks + scan[_i4];
            int tmpDst = POff + Vp8EncoderDsp.I4TMP;   // scratch buffer
            int bestMode = -1;
            long bestD = 0, bestSD = 0, bestH = 0, bestR = 0, bestScore = MaxCost;
            uint bestNz = 0;

            Vp8EncoderDsp.PredictLuma4(_yuv, POff, _i4Boundary, _i4Top);
            for (int mode = 0; mode < 10; mode++)
            {
                uint nz = (ReconstructIntra4(tmpLevels, src, tmpDst, mode) ? 1u : 0u) << _i4;

                long d = Vp8EncoderDsp.Sse(_yuv, src, _yuv, tmpDst, 4, 4);
                long sd = tlambda != 0 ? Mult8B(tlambda, Vp8EncoderDsp.TDisto4x4(_yuv, src, _yuv, tmpDst, Vp8EncoderDsp.WeightY)) : 0;
                long h = costs[modeCosts + mode];

                // Penalise complex modes on flat areas, so they are not mispredicted.
                long r = mode > 0 && Vp8EncoderDsp.IsFlat(tmpLevels, numBlocks, FlatnessLimitI4) ? FlatnessPenalty * numBlocks : 0;

                // Early out.
                long score = (r + h) * lambda + RdDistoMult * (d + sd);
                if (bestMode >= 0 && score >= bestScore)
                    continue;

                // Finish computing the score.
                r += GetCostLuma4(tmpLevels);
                score = (r + h) * lambda + RdDistoMult * (d + sd);

                if (bestMode < 0 || score < bestScore)
                {
                    bestD = d;
                    bestSD = sd;
                    bestH = h;
                    bestR = r;
                    bestScore = score;
                    bestNz = nz;
                    bestMode = mode;
                    (tmpDst, bestBlock) = (bestBlock, tmpDst);
                    tmpLevels.CopyTo(rdBest.YAcLevels.AsSpan(16 * _i4));
                }
            }

            // AddScore of this block's best, scored for the mode decision.
            long blockScore = (bestR + bestH) * m.LambdaMode + RdDistoMult * (bestD + bestSD);
            rdBest.D += bestD;
            rdBest.SD += bestSD;
            rdBest.R += bestR;
            rdBest.H += bestH;
            rdBest.Nz |= bestNz;
            rdBest.Score += blockScore;
            if (rdBest.Score >= rd.Score)
                return false;

            totalHeaderBits += (int)bestH;   // the best mode's cost
            if (totalHeaderBits > _maxI4HeaderBits)
                return false;

            // Copy the chosen samples into place if they are not there already.
            if (bestBlock != bestBlocks + scan[_i4])
            {
                for (int y = 0; y < 4; y++)
                    _yuv.AsSpan(bestBlock + y * Bps, 4).CopyTo(_yuv.AsSpan(bestBlocks + scan[_i4] + y * Bps));
            }

            rd.ModesI4[_i4] = (byte)bestMode;
            _topNz[_i4 & 3] = _leftNz[_i4 >> 2] = bestNz != 0 ? 1 : 0;
        }
        while (RotateI4(bestBlocks));

        // Intra 4x4 wins.
        rd.CopyScore(rdBest);
        SetIntra4Mode(rd.ModesI4);
        SwapOut();
        rdBest.YAcLevels.CopyTo(rd.YAcLevels, 0);
        return true;
    }

    private void PickBestUv(ModeScore rd)
    {
        const int numBlocks = 8;
        var m = _dqm[_mbInfo[_mb].Segment];
        int lambda = m.LambdaUv;
        int src = InOff + UOff;
        int tmpDst = _out2Off + UOff;   // scratch buffer
        int dst0 = _outOff + UOff;
        int dst = dst0;
        var rdUv = _rdUv;
        long bestD = 0, bestSD = 0, bestH = 0, bestR = 0, bestScore = MaxCost;
        uint bestNz = 0;

        rd.ModeUv = -1;
        for (int mode = 0; mode < 4; mode++)
        {
            rdUv.Nz = (uint)ReconstructUv(rdUv, tmpDst, mode);

            long d = Vp8EncoderDsp.Sse(_yuv, src, _yuv, tmpDst, 16, 8);
            long h = Vp8EncoderTables.FixedCostsUv[mode];
            // No texture distortion for chroma: it tends to flatten areas.
            long r = GetCostUv(rdUv);
            if (mode > 0 && Vp8EncoderDsp.IsFlat(rdUv.UvLevels, numBlocks, FlatnessLimitUv))
                r += FlatnessPenalty * numBlocks;

            long score = (r + h) * lambda + RdDistoMult * d;
            if (mode == 0 || score < bestScore)
            {
                bestD = d;
                bestSD = 0;
                bestH = h;
                bestR = r;
                bestScore = score;
                bestNz = rdUv.Nz;
                rd.ModeUv = mode;
                rdUv.UvLevels.CopyTo(rd.UvLevels, 0);
                if (_useErrorDiffusion)
                    rdUv.Derr.CopyTo(rd.Derr, 0);
                (dst, tmpDst) = (tmpDst, dst);
            }
        }

        _mbInfo[_mb].UvMode = (byte)rd.ModeUv;
        rd.D += bestD;
        rd.SD += bestSD;
        rd.R += bestR;
        rd.H += bestH;
        rd.Nz |= bestNz;
        rd.Score += bestScore;
        if (dst != dst0)
        {
            for (int y = 0; y < 8; y++)
                _yuv.AsSpan(dst + y * Bps, 16).CopyTo(_yuv.AsSpan(dst0 + y * Bps));
        }

        if (_useErrorDiffusion)
            StoreDiffusionErrors(rd);
    }

    // ---------------------------------------------------------------- rates

    private int GetCostLuma16(ModeScore rd)
    {
        NzToBytes();   // re-import the non-zero context
        int r = _proba.GetResidualCost(_topNz[8] + _leftNz[8], 1, 0, rd.YDcLevels);
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int ctx = _topNz[x] + _leftNz[y];
                var levels = rd.YAcLevels.AsSpan(16 * (x + y * 4), 16);
                r += _proba.GetResidualCost(ctx, 0, 1, levels);
                _topNz[x] = _leftNz[y] = Vp8EncoderProba.LastNonZero(levels) >= 0 ? 1 : 0;
            }
        }

        return r;
    }

    private int GetCostLuma4(ReadOnlySpan<short> levels)
    {
        int x = _i4 & 3, y = _i4 >> 2;
        return _proba.GetResidualCost(_topNz[x] + _leftNz[y], 3, 0, levels);
    }

    private int GetCostUv(ModeScore rd)
    {
        NzToBytes();   // re-import the non-zero context
        int r = 0;
        for (int ch = 0; ch <= 2; ch += 2)
        {
            for (int y = 0; y < 2; y++)
            {
                for (int x = 0; x < 2; x++)
                {
                    int ctx = _topNz[4 + ch + x] + _leftNz[4 + ch + y];
                    var levels = rd.UvLevels.AsSpan(16 * (ch * 2 + x + y * 2), 16);
                    r += _proba.GetResidualCost(ctx, 2, 0, levels);
                    _topNz[4 + ch + x] = _leftNz[4 + ch + y] = Vp8EncoderProba.LastNonZero(levels) >= 0 ? 1 : 0;
                }
            }
        }

        return r;
    }

    /// <summary>The levels, modes and score of a macroblock being decided (VP8ModeScore).</summary>
    private sealed class ModeScore
    {
        public long D, SD;              // distortion, spectral distortion
        public long H, R, Score;        // header bits, rate, score
        public readonly short[] YDcLevels = new short[16];
        public readonly short[] YAcLevels = new short[16 * 16];
        public readonly short[] UvLevels = new short[8 * 16];
        public int ModeI16;
        public readonly byte[] ModesI4 = new byte[16];
        public int ModeUv;
        public uint Nz;
        public readonly sbyte[] Derr = new sbyte[6];   // [U, V][err1, err2, err3]

        public void InitScore()
        {
            D = SD = R = H = 0;
            Nz = 0;
            Score = MaxCost;
        }

        public void CopyScore(ModeScore src)
        {
            D = src.D;
            SD = src.SD;
            R = src.R;
            H = src.H;
            Nz = src.Nz;
            Score = src.Score;
        }

        public void CopyAllFrom(ModeScore src)
        {
            CopyScore(src);
            src.YDcLevels.CopyTo(YDcLevels, 0);
            src.YAcLevels.CopyTo(YAcLevels, 0);
            src.UvLevels.CopyTo(UvLevels, 0);
            src.ModesI4.CopyTo(ModesI4, 0);
            src.Derr.CopyTo(Derr, 0);
            ModeI16 = src.ModeI16;
            ModeUv = src.ModeUv;
        }
    }
}
