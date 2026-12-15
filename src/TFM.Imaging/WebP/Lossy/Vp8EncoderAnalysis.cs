// Ported from libwebp 1.6.0 src/enc/analysis_enc.c (single threaded).
// Copyright 2011 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// The analysis pass: each macroblock's susceptibility ("alpha", how easily its DCT coefficients
/// compress) from coefficient histograms of its best predictions, then a k-means split of the
/// alpha histogram into the segments, each of which later gets its own quantiser and filter.
/// </summary>
internal sealed partial class Vp8Encoder
{
    private const int MaxAlpha = 255;
    private const int AlphaScale = 2 * MaxAlpha;
    private const int MaxItersKMeans = 6;
    private const int MaxIntra16Mode = 2;   // only DC and TM are inspected for alpha
    private const int MaxUvMode = 2;

    private void Analyze()
    {
        // With four segments (the default) the analysis always runs (do_segments).
        Span<int> alphas = stackalloc int[MaxAlpha + 1];
        alphas.Clear();
        // libwebp also averages the mixed alpha, but only its JPEG size emulation reads it.
        int uvAlpha = 0;

        IteratorInit();
        do
        {
            // Pretend the reconstruction is lossless: the boundary comes from the source.
            Import(sourceBoundary: true);
            MbAnalyze(alphas, ref uvAlpha);
        }
        while (Next());

        _uvAlpha = uvAlpha / (_mbW * _mbH);
        AssignSegments(alphas);
    }

    private static int GetAlpha(int maxValue, int lastNonZero) =>
        maxValue > 1 ? AlphaScale * lastNonZero / maxValue : 0;

    private void MbAnalyze(Span<int> alphas, ref int uvAlpha)
    {
        SetIntra16Mode(0);
        _mbInfo[_mb].Skip = false;
        _mbInfo[_mb].Segment = 0;

        int bestAlpha = MbAnalyzeBestIntra16Mode();
        int bestUvAlpha = MbAnalyzeBestUvMode();

        // Final susceptibility mix.
        bestAlpha = (3 * bestAlpha + bestUvAlpha + 2) >> 2;
        bestAlpha = Math.Clamp(MaxAlpha - bestAlpha, 0, MaxAlpha);
        alphas[bestAlpha]++;
        _mbInfo[_mb].Alpha = (byte)bestAlpha;

        uvAlpha += bestUvAlpha;
    }

    private int MbAnalyzeBestIntra16Mode()
    {
        int bestAlpha = -1;
        int bestMode = 0;
        MakeLuma16Preds();
        var i16Offsets = Vp8EncoderDsp.I16ModeOffsets;
        for (int mode = 0; mode < MaxIntra16Mode; mode++)
        {
            var (maxValue, lastNonZero) = Vp8EncoderDsp.CollectHistogram(_yuv, InOff + YOff, _yuv, POff + i16Offsets[mode], 0, 16);
            int alpha = GetAlpha(maxValue, lastNonZero);
            if (alpha > bestAlpha)
            {
                bestAlpha = alpha;
                bestMode = mode;
            }
        }

        SetIntra16Mode(bestMode);
        return bestAlpha;
    }

    private int MbAnalyzeBestUvMode()
    {
        int bestAlpha = -1;
        int smallestAlpha = 0;
        int bestMode = 0;
        MakeChroma8Preds();
        var uvOffsets = Vp8EncoderDsp.UvModeOffsets;
        for (int mode = 0; mode < MaxUvMode; mode++)
        {
            var (maxValue, lastNonZero) = Vp8EncoderDsp.CollectHistogram(_yuv, InOff + UOff, _yuv, POff + uvOffsets[mode], 16, 16 + 4 + 4);
            int alpha = GetAlpha(maxValue, lastNonZero);
            if (alpha > bestAlpha)
                bestAlpha = alpha;
            // The best prediction mode tends to be the one with the smallest alpha.
            if (mode == 0 || alpha < smallestAlpha)
            {
                smallestAlpha = alpha;
                bestMode = mode;
            }
        }

        _mbInfo[_mb].UvMode = (byte)bestMode;
        return bestAlpha;
    }

    /// <summary>Simplified k-means over the alpha histogram, then each macroblock's segment.</summary>
    private void AssignSegments(ReadOnlySpan<int> alphas)
    {
        int nb = Math.Min(_numSegments, NumMbSegments);
        Span<int> centers = stackalloc int[NumMbSegments];
        Span<int> map = stackalloc int[MaxAlpha + 1];
        Span<int> accum = stackalloc int[NumMbSegments];
        Span<int> distAccum = stackalloc int[NumMbSegments];
        map.Clear();
        int weightedAverage = 0;

        // Bracket the input.
        int n;
        for (n = 0; n <= MaxAlpha && alphas[n] == 0; n++)
        {
        }

        int minA = n;
        for (n = MaxAlpha; n > minA && alphas[n] == 0; n--)
        {
        }

        int maxA = n;
        int rangeA = maxA - minA;

        // Spread the initial centres evenly.
        for (int k = 0, m = 1; k < nb; k++, m += 2)
            centers[k] = minA + m * rangeA / (2 * nb);

        for (int k = 0; k < MaxItersKMeans; k++)
        {
            accum.Clear();
            distAccum.Clear();

            // Assign the nearest centre to each alpha.
            n = 0;
            for (int a = minA; a <= maxA; a++)
            {
                if (alphas[a] != 0)
                {
                    while (n + 1 < nb && Math.Abs(a - centers[n + 1]) < Math.Abs(a - centers[n]))
                        n++;
                    map[a] = n;
                    distAccum[n] += a * alphas[a];
                    accum[n] += alphas[a];
                }
            }

            // Move each centre to the middle of its cloud.
            int displaced = 0;
            weightedAverage = 0;
            int totalWeight = 0;
            for (n = 0; n < nb; n++)
            {
                if (accum[n] != 0)
                {
                    int newCenter = (distAccum[n] + accum[n] / 2) / accum[n];
                    displaced += Math.Abs(centers[n] - newCenter);
                    centers[n] = newCenter;
                    weightedAverage += newCenter * accum[n];
                    totalWeight += accum[n];
                }
            }

            weightedAverage = (weightedAverage + totalWeight / 2) / totalWeight;
            if (displaced < 5)
                break;
        }

        // Map each macroblock's alpha to the closest centre.
        int mbCount = _mbW * _mbH;
        for (int i = 0; i < mbCount; i++)
        {
            ref var mb = ref _mbInfo[i];
            int segment = map[mb.Alpha];
            mb.Segment = (byte)segment;
            mb.Alpha = (byte)centers[segment];
        }

        // libwebp smooths the segment map only with preprocessing flag 1, off by default.
        SetSegmentAlphas(centers[..nb], weightedAverage);
    }

    private void SetSegmentAlphas(ReadOnlySpan<int> centers, int mid)
    {
        int nb = centers.Length;
        int min = centers[0], max = centers[0];
        if (nb > 1)
        {
            for (int n = 0; n < nb; n++)
            {
                if (min > centers[n])
                    min = centers[n];
                if (max < centers[n])
                    max = centers[n];
            }
        }

        if (max == min)
            max = min + 1;
        for (int n = 0; n < nb; n++)
        {
            int alpha = 255 * (centers[n] - mid) / (max - min);
            int beta = 255 * (centers[n] - min) / (max - min);
            _dqm[n].Alpha = Math.Clamp(alpha, -127, 127);
            _dqm[n].Beta = Math.Clamp(beta, 0, 255);
        }
    }

    private void MakeLuma16Preds() =>
        Vp8EncoderDsp.PredictLuma16(_yuv, POff, _left.AsSpan(YLeft, 17), _x > 0, _topY.AsSpan(_topYOff), _y > 0);

    private void MakeChroma8Preds() =>
        Vp8EncoderDsp.PredictChroma8(_yuv, POff, _left.AsSpan(ULeft, 25), _x > 0, _topUv.AsSpan(_topUvOff), _y > 0);
}
