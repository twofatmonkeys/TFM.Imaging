// Ported from libwebp 1.6.0 src/enc/frame_enc.c (VP8EncTokenLoop, RecordTokens, SetLoopParams),
// src/enc/filter_enc.c (VP8AdjustFilterStrength without autofilter), src/enc/syntax_enc.c
// (GeneratePartition0 and the frame header) and src/enc/tree_enc.c (VP8CodeIntraModes).
// Copyright 2011 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

using TFM.Imaging.Internal;

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// The coding pass and the bitstream: one pass over the macroblocks recording tokens, with the
/// probabilities refreshed from the statistics so far about eight times, then partition 0 (the
/// headers and every macroblock's modes) and the token partition written with the final
/// probabilities.
/// </summary>
internal sealed partial class Vp8Encoder
{
    private const int MinCount = 96;   // macroblocks before the probabilities are first refreshed
    private const int FrameHeaderSize = 10;
    private const int MaxPartition0Size = 1 << 19;
    // libwebp keeps 2 KiB of headroom below the partition 0 limit; costs are in 1/256 bit.
    private const ulong Partition0SizeLimit = (MaxPartition0Size - 2048UL) << 11;

    /// <summary>
    /// The coding pass (VP8EncTokenLoop with one pass and no size or PSNR target): decides and
    /// reconstructs every macroblock, records its tokens, and writes them into the token partition
    /// once the final probabilities are known. The caller disposes the returned partition.
    /// </summary>
    private Vp8BitWriter TokenLoop()
    {
        int maxCount = Math.Max((_mbW * _mbH) >> 3, MinCount);
        while (true)
        {
            ulong sizeP0 = 0;
            int count = maxCount;

            IteratorInit();
            SetLoopParams(_quality);
            _proba.ResetStats();
            _proba.ClearTokens();
            do
            {
                Import(sourceBoundary: false);
                if (--count < 0)
                {
                    // Refresh the cost tables the rate-distortion decisions use.
                    _proba.FinalizeTokenProbas();
                    _proba.CalculateLevelCosts();
                    count = maxCount;
                }

                Decimate(_rd);
                RecordTokens(_rd);
                sizeP0 += (ulong)_rd.H;
                SaveBoundary();
            }
            while (Next());

            sizeP0 += (ulong)_segmentHeaderSize;
            if (_maxI4HeaderBits > 0 && sizeP0 > Partition0SizeLimit)
            {
                // Partition 0 would overflow: limit the intra 4x4 header bits harder and start over.
                _maxI4HeaderBits >>= 1;
                continue;
            }

            break;
        }

        _proba.FinalizeTokenProbas();
        var partition = new Vp8BitWriter(_mbW * _mbH * AverageBytesPerMb[_baseQuant >> 4]);
        _proba.EmitTokens(partition);
        partition.Finish();
        AdjustFilterStrength();
        return partition;
    }

    private static ReadOnlySpan<byte> AverageBytesPerMb => [50, 24, 16, 9, 7, 5, 3, 2];

    private void SetLoopParams(float q)
    {
        SetSegmentParams(Math.Clamp(q, 0f, 100f));
        SetSegmentProbas();
        _proba.CalculateLevelCosts();   // ResetStats in libwebp; the skip count is unused here
    }

    private void RecordTokens(ModeScore rd)
    {
        NzToBytes();
        int acType, first;
        if (_mbInfo[_mb].IsI16)
        {
            int ctx = _topNz[8] + _leftNz[8];
            _topNz[8] = _leftNz[8] = _proba.RecordCoeffTokens(ctx, 1, 0, rd.YDcLevels) ? 1 : 0;
            acType = 0;
            first = 1;
        }
        else
        {
            acType = 3;
            first = 0;
        }

        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int ctx = _topNz[x] + _leftNz[y];
                _topNz[x] = _leftNz[y] = _proba.RecordCoeffTokens(ctx, acType, first, rd.YAcLevels.AsSpan(16 * (x + y * 4), 16)) ? 1 : 0;
            }
        }

        for (int ch = 0; ch <= 2; ch += 2)
        {
            for (int y = 0; y < 2; y++)
            {
                for (int x = 0; x < 2; x++)
                {
                    int ctx = _topNz[4 + ch + x] + _leftNz[4 + ch + y];
                    var levels = rd.UvLevels.AsSpan(16 * (ch * 2 + x + y * 2), 16);
                    _topNz[4 + ch + x] = _leftNz[4 + ch + y] = _proba.RecordCoeffTokens(ctx, 2, 0, levels) ? 1 : 0;
                }
            }
        }

        BytesToNz();
    }

    /// <summary>
    /// Raises each segment's filter strength to smooth the largest DC step of its blocky
    /// macroblocks, and sets the frame level to the strongest (VP8AdjustFilterStrength).
    /// </summary>
    private void AdjustFilterStrength()
    {
        int maxLevel = 0;
        for (int s = 0; s < NumMbSegments; s++)
        {
            var m = _dqm[s];
            // The >> 3 accounts for the inverse WHT scaling.
            int delta = (m.MaxEdge * m.Y2.Q[1]) >> 3;
            int level = FilterStrengthFromDelta(_filterHeaderSharpness, delta);
            if (level > m.FStrength)
                m.FStrength = level;
            if (maxLevel < m.FStrength)
                maxLevel = m.FStrength;
        }

        _filterLevel = maxLevel;
    }

    // ---------------------------------------------------------------- bitstream

    /// <summary>Assembles the VP8 frame: frame header, partition 0, the token partition.</summary>
    private PooledBuffer Write(Vp8BitWriter tokens)
    {
        using var bw = new Vp8BitWriter(_mbW * _mbH * 7 / 8);
        GeneratePartition0(bw);

        int size0 = bw.Size;
        if (size0 >= MaxPartition0Size)
            throw ImagingException.LimitExceeded(ImageFormat.WebP, "The VP8 first partition is too large; the image has too many macroblocks to encode.");

        long total = FrameHeaderSize + (long)size0 + tokens.Size;
        if (total > Array.MaxLength)
            throw ImagingException.LimitExceeded(ImageFormat.WebP, "The VP8 frame is too large to encode.");

        var frame = PooledBuffer.Rent((int)total);
        var output = frame.Span;
        // RFC 6386 section 9.1: key frame, profile, shown, then the partition 0 size.
        const int profile = 0;   // normal loop filter with bicubic reconstruction (libwebp's choice when filtering)
        uint bits = (uint)(0 | (profile << 1) | (1 << 4) | (size0 << 5));
        output[0] = (byte)bits;
        output[1] = (byte)(bits >> 8);
        output[2] = (byte)(bits >> 16);
        output[3] = 0x9D;
        output[4] = 0x01;
        output[5] = 0x2A;
        output[6] = (byte)_width;
        output[7] = (byte)(_width >> 8);
        output[8] = (byte)_height;
        output[9] = (byte)(_height >> 8);
        bw.Written.CopyTo(output[FrameHeaderSize..]);
        tokens.Written.CopyTo(output[(FrameHeaderSize + size0)..]);
        return frame;
    }

    private void GeneratePartition0(Vp8BitWriter bw)
    {
        bw.PutBitUniform(0);   // colour space
        bw.PutBitUniform(0);   // clamping type

        PutSegmentHeader(bw);
        PutFilterHeader(bw);
        bw.PutBits(0, 2);      // one token partition
        PutQuant(bw);
        bw.PutBitUniform(0);   // no probability refresh: there is only one frame
        _proba.WriteProbas(bw);
        bw.PutBitUniform(0);   // no skip probability: libwebp's token loop codes every block
        CodeIntraModes(bw);
        bw.Finish();
    }

    private void PutSegmentHeader(Vp8BitWriter bw)
    {
        if (!bw.PutBitUniform(_numSegments > 1))
            return;

        // The quantiser and filter strength are always updated, as absolute values.
        bw.PutBitUniform(_updateMap);
        bw.PutBitUniform(1);   // update segment data
        bw.PutBitUniform(1);   // absolute values
        for (int s = 0; s < NumMbSegments; s++)
            bw.PutSignedBits(_dqm[s].Quant, 7);
        for (int s = 0; s < NumMbSegments; s++)
            bw.PutSignedBits(_dqm[s].FStrength, 6);

        if (_updateMap)
        {
            for (int s = 0; s < 3; s++)
            {
                if (bw.PutBitUniform(_segmentProbas[s] != 255))
                    bw.PutBits(_segmentProbas[s], 8);
            }
        }
    }

    private void PutFilterHeader(Vp8BitWriter bw)
    {
        bw.PutBitUniform(_filterSimple);
        bw.PutBits((uint)_filterLevel, 6);
        bw.PutBits((uint)_filterHeaderSharpness, 3);
        bw.PutBitUniform(0);   // no loop filter deltas: libwebp's i4x4_lf_delta is 0
    }

    private void PutQuant(Vp8BitWriter bw)
    {
        bw.PutBits((uint)_baseQuant, 7);
        bw.PutSignedBits(0, 4);   // y1 DC delta
        bw.PutSignedBits(0, 4);   // y2 DC delta
        bw.PutSignedBits(0, 4);   // y2 AC delta
        bw.PutSignedBits(_dqUvDc, 4);
        bw.PutSignedBits(_dqUvAc, 4);
    }

    /// <summary>Every macroblock's segment and modes (VP8CodeIntraModes).</summary>
    private void CodeIntraModes(Vp8BitWriter bw)
    {
        var bmodeProbs = Vp8Tables.BModeProbs;
        for (int mbY = 0; mbY < _mbH; mbY++)
        {
            for (int mbX = 0; mbX < _mbW; mbX++)
            {
                var mb = _mbInfo[mbY * _mbW + mbX];
                int preds = _predsOrigin + mbY * 4 * _predsW + mbX * 4;
                if (_updateMap)
                {
                    int s = mb.Segment;
                    if (bw.PutBit(s >= 2, _segmentProbas[0]))
                        bw.PutBit(s & 1, _segmentProbas[2]);
                    else
                        bw.PutBit(s & 1, _segmentProbas[1]);
                }

                if (bw.PutBit(mb.IsI16, 145))
                {
                    int mode = _preds[preds];
                    if (bw.PutBit(mode == Vp8Dsp.TmPred || mode == Vp8Dsp.HPred, 156))
                        bw.PutBit(mode == Vp8Dsp.TmPred, 128);
                    else
                        bw.PutBit(mode == Vp8Dsp.VPred, 163);
                }
                else
                {
                    int topPred = preds - _predsW;
                    for (int y = 0; y < 4; y++)
                    {
                        int left = _preds[preds - 1];
                        for (int x = 0; x < 4; x++)
                        {
                            var probas = bmodeProbs.Slice((_preds[topPred + x] * 10 + left) * 9, 9);
                            left = PutI4Mode(bw, _preds[preds + x], probas);
                        }

                        topPred = preds;
                        preds += _predsW;
                    }
                }

                int uvMode = mb.UvMode;
                if (bw.PutBit(uvMode != Vp8Dsp.DcPred, 142) && bw.PutBit(uvMode != Vp8Dsp.VPred, 114))
                    bw.PutBit(uvMode != Vp8Dsp.HPred, 183);   // else TM
            }
        }
    }

    private static int PutI4Mode(Vp8BitWriter bw, int mode, ReadOnlySpan<byte> prob)
    {
        if (bw.PutBit(mode != Vp8Dsp.BDcPred, prob[0]) &&
            bw.PutBit(mode != Vp8Dsp.BTmPred, prob[1]) &&
            bw.PutBit(mode != Vp8Dsp.BVePred, prob[2]))
        {
            if (!bw.PutBit(mode >= Vp8Dsp.BLdPred, prob[3]))
            {
                if (bw.PutBit(mode != Vp8Dsp.BHePred, prob[4]))
                    bw.PutBit(mode != Vp8Dsp.BRdPred, prob[5]);
            }
            else if (bw.PutBit(mode != Vp8Dsp.BLdPred, prob[6]) && bw.PutBit(mode != Vp8Dsp.BVlPred, prob[7]))
            {
                bw.PutBit(mode != Vp8Dsp.BHdPred, prob[8]);
            }
        }

        return mode;
    }
}
