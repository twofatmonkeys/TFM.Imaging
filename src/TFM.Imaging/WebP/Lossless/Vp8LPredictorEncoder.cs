// The forward predictor and cross-colour transforms of the lossless encoder: per tile, the
// predictor mode or colour multipliers whose residuals cost fewest bits, then the image turned
// into residuals. A port of libwebp's src/enc/predictor_enc.c and the residual, colour transform
// and histogram helpers of src/dsp/lossless_enc.c (BSD-3-Clause, see THIRD-PARTY-NOTICES.txt),
// for exact (no near lossless) encoding with one predictor tile size: up to libwebp's method 4
// the smallest and largest sizes it tries are the same. Low effort (method 0) searches nothing:
// every tile takes the select predictor.

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TFM.Imaging.WebP.Lossless;

internal static class Vp8LPredictorEncoder
{
    public const int MaxTransformBits = 9;

    private const int HistoSize = 4 * 256;
    private const int NumPredModes = 14;
    private const uint LowEffortMode = 11;
    private const uint Black = 0xFF000000;
    private static readonly long SpatialPredictorBias = 15L << Vp8LEntropy.PrecisionBits;

    // ---------------------------------------------------------------------------------------
    // Predictor transform

    /// <summary>
    /// Chooses a predictor mode for every tile of 2^<paramref name="bits"/> pixels, writes the
    /// modes (in green) to <paramref name="modes"/>, possibly at a coarser tile size when
    /// neighbouring tiles agree, and replaces <paramref name="argb"/> by its residuals. With
    /// <paramref name="lowEffort"/> every tile gets the select predictor (mode 11) at the size given.
    /// </summary>
    public static int ResidualImage(int width, int height, int bits, bool lowEffort, Span<uint> argb, Span<uint> modes)
    {
        int tilesPerRow = Vp8LEntropy.SubSampleSize(width, bits);
        int tilesPerCol = Vp8LEntropy.SubSampleSize(height, bits);
        if (lowEffort)
        {
            modes[..(tilesPerRow * tilesPerCol)].Fill(Black | (LowEffortMode << 8));
            CopyImageWithPrediction(width, height, bits, modes, argb);
            return bits;
        }

        uint[] histograms = ArrayPool<uint>.Shared.Rent(NumPredModes * HistoSize + HistoSize + (1 << MaxTransformBits));
        try
        {
            var histos = histograms.AsSpan(0, NumPredModes * HistoSize);
            var accumulated = histograms.AsSpan(NumPredModes * HistoSize, HistoSize);
            var residuals = histograms.AsSpan(NumPredModes * HistoSize + HistoSize, 1 << MaxTransformBits);
            histos.Clear();
            accumulated.Clear();

            // The entropy terms of the accumulated histogram, kept up with it: every mode of a
            // tile is costed against the same one.
            var combined = new AccumulatedTerms();
            for (int tileY = 0; tileY < tilesPerCol; tileY++)
            {
                for (int tileX = 0; tileX < tilesPerRow; tileX++)
                {
                    TileResidualHistograms(width, height, tileX, tileY, bits, argb, histos, residuals);
                    BestPredictorForTile(histos, accumulated, ref combined, modes, tileX, tileY, tilesPerRow);
                    histos.Clear();
                }
            }
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(histograms);
        }

        int bestBits = OptimizeSampling(modes, width, height, bits, MaxTransformBits);
        CopyImageWithPrediction(width, height, bestBits, modes, argb);
        return bestBits;
    }

    /// <summary>Counts the residuals of every predictor mode over one tile.</summary>
    private static void TileResidualHistograms(int width, int height, int tileX, int tileY, int bits, ReadOnlySpan<uint> argb,
        Span<uint> histos, Span<uint> residuals)
    {
        int startX = tileX << bits;
        int startY = tileY << bits;
        int tileSize = 1 << bits;
        int maxY = Math.Min(tileSize, height - startY);
        int maxX = Math.Min(tileSize, width - startX);
        var output = residuals[..maxX];
        for (int mode = 0; mode < NumPredModes; mode++)
        {
            var histo = histos.Slice(mode * HistoSize, HistoSize);
            for (int y = startY; y < startY + maxY; y++)
            {
                var current = argb.Slice(y * width);
                var upper = y > 0 ? argb.Slice((y - 1) * width) : default;
                Residuals(mode, current, upper, y, startX, output, Vector128.IsHardwareAccelerated);
                foreach (uint r in output)
                    UpdateHisto(histo, r);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UpdateHisto(Span<uint> histo, uint argb)
    {
        histo[(int)(argb >> 24)]++;
        histo[256 + (int)((argb >> 16) & 0xFF)]++;
        histo[512 + (int)((argb >> 8) & 0xFF)]++;
        histo[768 + (int)(argb & 0xFF)]++;
    }

    /// <summary>
    /// For each of the four channels of the accumulated histogram, what
    /// <see cref="Vp8LEntropy.PrepareCombined"/> gives: v * log2(v) of every count, their total
    /// and the sum of the counts.
    /// </summary>
    [InlineArray(HistoSize)]
    private struct SLogs
    {
        private ulong _first;
    }

    private struct AccumulatedTerms
    {
        public SLogs SLog;
        public ulong Total0, Total1, Total2, Total3;
        public uint Sum0, Sum1, Sum2, Sum3;
    }

    private static void BestPredictorForTile(ReadOnlySpan<uint> histos, Span<uint> accumulated, ref AccumulatedTerms combined, Span<uint> modes,
        int tileX, int tileY, int tilesPerRow)
    {
        int leftMode = tileX > 0 ? (int)(modes[tileY * tilesPerRow + tileX - 1] >> 8) & 0xFF : 0xFF;
        int aboveMode = tileY > 0 ? (int)(modes[(tileY - 1) * tilesPerRow + tileX] >> 8) & 0xFF : 0xFF;
        long bestDiff = long.MaxValue;
        int bestMode = 0;
        for (int mode = 0; mode < NumPredModes; mode++)
        {
            long diff = SpatialHistogramCost(accumulated, in combined, histos.Slice(mode * HistoSize, HistoSize), mode, leftMode, aboveMode);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestMode = mode;
            }
        }

        var best = histos.Slice(bestMode * HistoSize, HistoSize);
        Span<ulong> slog = combined.SLog;
        Span<ulong> totals = [combined.Total0, combined.Total1, combined.Total2, combined.Total3];
        Span<uint> sums = [combined.Sum0, combined.Sum1, combined.Sum2, combined.Sum3];
        for (int i = 0; i < HistoSize; i++)
        {
            uint added = best[i];
            if (added == 0)
                continue;
            accumulated[i] += added;
            ulong term = Vp8LEntropy.FastSLog2(accumulated[i]);
            totals[i >> 8] += term - slog[i];
            sums[i >> 8] += added;
            slog[i] = term;
        }

        (combined.Total0, combined.Total1, combined.Total2, combined.Total3) = (totals[0], totals[1], totals[2], totals[3]);
        (combined.Sum0, combined.Sum1, combined.Sum2, combined.Sum3) = (sums[0], sums[1], sums[2], sums[3]);
        modes[tileY * tilesPerRow + tileX] = Black | ((uint)bestMode << 8);
    }

    private static long SpatialHistogramCost(ReadOnlySpan<uint> accumulated, in AccumulatedTerms combined, ReadOnlySpan<uint> tile, int mode,
        int leftMode, int aboveMode)
    {
        ReadOnlySpan<ulong> slog = combined.SLog;
        ReadOnlySpan<ulong> totals = [combined.Total0, combined.Total1, combined.Total2, combined.Total3];
        ReadOnlySpan<uint> sums = [combined.Sum0, combined.Sum1, combined.Sum2, combined.Sum3];
        long result = 0;
        for (int i = 0; i < 4; i++)
        {
            result += PredictionCostBias(tile.Slice(i * 256, 256), 1, 94);
            result += (long)Vp8LEntropy.CombinedShannonEntropy(tile.Slice(i * 256, 256), accumulated.Slice(i * 256, 256),
                slog.Slice(i * 256, 256), totals[i], sums[i]);
        }

        if (mode == leftMode)
            result -= SpatialPredictorBias;
        if (mode == aboveMode)
            result -= SpatialPredictorBias;
        return result;
    }

    /// <summary>A bonus (negative cost) for residuals near zero; <paramref name="expValue"/> is in hundredths.</summary>
    private static long PredictionCostBias(ReadOnlySpan<uint> counts, ulong weight0, ulong expValue)
    {
        const int significantSymbols = 256 >> 4;
        const ulong expDecayFactor = 6;
        ulong bits = (weight0 * counts[0]) << Vp8LEntropy.PrecisionBits;
        expValue <<= Vp8LEntropy.PrecisionBits;
        for (int i = 1; i < significantSymbols; i++)
        {
            bits += (ulong)Vp8LEntropy.DivRound((long)(expValue * (counts[i] + counts[256 - i])), 100);
            expValue = (ulong)Vp8LEntropy.DivRound((long)(expDecayFactor * expValue), 10);
        }

        return -Vp8LEntropy.DivRound((long)bits, 10);
    }

    /// <summary>Replaces the image by its residuals under the chosen modes, a row at a time.</summary>
    private static void CopyImageWithPrediction(int width, int height, int bits, ReadOnlySpan<uint> modes, Span<uint> argb)
    {
        int tilesPerRow = Vp8LEntropy.SubSampleSize(width, bits);
        uint[] rows = ArrayPool<uint>.Shared.Rent(2 * (width + 1));
        try
        {
            var upper = rows.AsSpan(0, width + 1);
            var current = rows.AsSpan(width + 1, width + 1);
            for (int y = 0; y < height; y++)
            {
                var swap = upper;
                upper = current;
                current = swap;

                // The row and, past its end, the first pixel of the next row: the top-right
                // neighbour of the last pixel of the row below.
                int copy = width + (y + 1 < height ? 1 : 0);
                argb.Slice(y * width, copy).CopyTo(current);

                var output = argb.Slice(y * width, width);
                for (int x = 0; x < width;)
                {
                    int mode = (int)(modes[(y >> bits) * tilesPerRow + (x >> bits)] >> 8) & 0xFF;
                    int end = Math.Min(x + (1 << bits), width);
                    Residuals(mode, current, upper, y, x, output[x..end], Vector128.IsHardwareAccelerated);
                    x = end;
                }
            }
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(rows);
        }
    }

    /// <summary>
    /// The residuals of one run of a row: the first pixel of the image against black, the rest
    /// of the first row against the left, the first column against the top, everything else
    /// against <paramref name="mode"/>. <paramref name="upper"/> reaches one pixel past the row.
    /// Every predictor comes from the source rows, so <paramref name="vectorised"/> takes four
    /// pixels a step, a channel to a byte lane, and leaves the tail to the scalar loops.
    /// </summary>
    internal static void Residuals(int mode, ReadOnlySpan<uint> current, ReadOnlySpan<uint> upper, int y, int xStart, Span<uint> output, bool vectorised)
    {
        int x = xStart;
        int end = xStart + output.Length;
        int o = 0;
        if (x == 0)
        {
            output[o++] = Vp8LEntropy.SubPixels(current[0], y == 0 ? Black : upper[0]);
            x++;
        }

        if (y == 0)
        {
            for (; x < end; x++)
                output[o++] = Vp8LEntropy.SubPixels(current[x], current[x - 1]);
            return;
        }

        if (vectorised && end - x >= Vector128<uint>.Count)
        {
            // The slices check once that every load and store below is inside its span.
            ref uint row = ref MemoryMarshal.GetReference(current[..end]);
            ref uint above = ref MemoryMarshal.GetReference(upper[..(end + 1)]);
            ref uint target = ref MemoryMarshal.GetReference(output);
            for (; x <= end - Vector128<uint>.Count; x += Vector128<uint>.Count, o += Vector128<uint>.Count)
            {
                var left = Vector128.LoadUnsafe(ref row, (nuint)(x - 1)).AsByte();
                var top = Vector128.LoadUnsafe(ref above, (nuint)x).AsByte();
                var topLeft = Vector128.LoadUnsafe(ref above, (nuint)(x - 1)).AsByte();
                var topRight = Vector128.LoadUnsafe(ref above, (nuint)(x + 1)).AsByte();
                var predicted = mode switch
                {
                    0 => Vector128.Create(Black).AsByte(),
                    1 => left,
                    2 => top,
                    3 => topRight,
                    4 => topLeft,
                    5 => Average2(Average2(left, topRight), top),
                    6 => Average2(left, topLeft),
                    7 => Average2(left, top),
                    8 => Average2(topLeft, top),
                    9 => Average2(top, topRight),
                    10 => Average2(Average2(left, topLeft), Average2(top, topRight)),
                    11 => Select(top, left, topLeft),
                    12 => ClampAddSubtractFull(left, top, topLeft),
                    _ => ClampAddSubtractHalf(Average2(left, top), topLeft)
                };
                (Vector128.LoadUnsafe(ref row, (nuint)x).AsByte() - predicted).AsUInt32().StoreUnsafe(ref target, (nuint)o);
            }
        }

        switch (mode)
        {
            case 1:
                for (; x < end; x++)
                    output[o++] = Vp8LEntropy.SubPixels(current[x], current[x - 1]);
                break;
            case 2:
                for (; x < end; x++)
                    output[o++] = Vp8LEntropy.SubPixels(current[x], upper[x]);
                break;
            case 3:
                for (; x < end; x++)
                    output[o++] = Vp8LEntropy.SubPixels(current[x], upper[x + 1]);
                break;
            case 4:
                for (; x < end; x++)
                    output[o++] = Vp8LEntropy.SubPixels(current[x], upper[x - 1]);
                break;
            case 5:
                for (; x < end; x++)
                    output[o++] = Vp8LEntropy.SubPixels(current[x], Vp8LTransforms.Average2(Vp8LTransforms.Average2(current[x - 1], upper[x + 1]), upper[x]));
                break;
            case 6:
                for (; x < end; x++)
                    output[o++] = Vp8LEntropy.SubPixels(current[x], Vp8LTransforms.Average2(current[x - 1], upper[x - 1]));
                break;
            case 7:
                for (; x < end; x++)
                    output[o++] = Vp8LEntropy.SubPixels(current[x], Vp8LTransforms.Average2(current[x - 1], upper[x]));
                break;
            case 8:
                for (; x < end; x++)
                    output[o++] = Vp8LEntropy.SubPixels(current[x], Vp8LTransforms.Average2(upper[x - 1], upper[x]));
                break;
            case 9:
                for (; x < end; x++)
                    output[o++] = Vp8LEntropy.SubPixels(current[x], Vp8LTransforms.Average2(upper[x], upper[x + 1]));
                break;
            case 10:
                for (; x < end; x++)
                {
                    uint predicted = Vp8LTransforms.Average2(Vp8LTransforms.Average2(current[x - 1], upper[x - 1]), Vp8LTransforms.Average2(upper[x], upper[x + 1]));
                    output[o++] = Vp8LEntropy.SubPixels(current[x], predicted);
                }

                break;
            case 11:
                for (; x < end; x++)
                    output[o++] = Vp8LEntropy.SubPixels(current[x], Vp8LTransforms.Select(upper[x], current[x - 1], upper[x - 1]));
                break;
            case 12:
                for (; x < end; x++)
                    output[o++] = Vp8LEntropy.SubPixels(current[x], Vp8LTransforms.ClampAddSubtractFull(current[x - 1], upper[x], upper[x - 1]));
                break;
            case 13:
                for (; x < end; x++)
                {
                    uint average = Vp8LTransforms.Average2(current[x - 1], upper[x]);
                    output[o++] = Vp8LEntropy.SubPixels(current[x], Vp8LTransforms.ClampAddSubtractHalf(average, upper[x - 1]));
                }

                break;
            default:
                for (; x < end; x++)
                    output[o++] = Vp8LEntropy.SubPixels(current[x], Black);
                break;
        }
    }

    /// <summary>Each channel's mean, rounded down: <see cref="Vp8LTransforms.Average2"/> on four pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Average2(Vector128<byte> a, Vector128<byte> b) => (a & b) + ((a ^ b) >> 1);

    /// <summary><see cref="Vp8LTransforms.Select"/> on four pixels: top where it is no further than left from left + top - top-left.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Select(Vector128<byte> top, Vector128<byte> left, Vector128<byte> topLeft)
    {
        var takeTop = Vector128.LessThanOrEqual(ChannelDistance(left, topLeft), ChannelDistance(top, topLeft));
        return Vector128.ConditionalSelect(takeTop.AsByte(), top, left);
    }

    /// <summary>The sum over the four channels of each pixel of |a - b|.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> ChannelDistance(Vector128<byte> a, Vector128<byte> b)
    {
        var pairs = (Vector128.Max(a, b) - Vector128.Min(a, b)).AsUInt16();
        var sums = ((pairs & Vector128.Create((ushort)0xFF)) + (pairs >> 8)).AsUInt32();
        return (sums & Vector128.Create(0xFFFFu)) + (sums >> 16);
    }

    /// <summary><see cref="Vp8LTransforms.ClampAddSubtractFull"/> on four pixels: a + b - c in each channel, held to a byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ClampAddSubtractFull(Vector128<byte> a, Vector128<byte> b, Vector128<byte> c)
    {
        var low = Vector128.WidenLower(a).AsInt16() + Vector128.WidenLower(b).AsInt16() - Vector128.WidenLower(c).AsInt16();
        var high = Vector128.WidenUpper(a).AsInt16() + Vector128.WidenUpper(b).AsInt16() - Vector128.WidenUpper(c).AsInt16();
        return Vector128.Narrow(ClampToByte(low), ClampToByte(high)).AsByte();
    }

    /// <summary><see cref="Vp8LTransforms.ClampAddSubtractHalf"/> on four pixels: a + (a - c) / 2 in each channel, the division towards zero, held to a byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ClampAddSubtractHalf(Vector128<byte> average, Vector128<byte> c)
    {
        return Vector128.Narrow(
            ClampToByte(AddHalfDifference(Vector128.WidenLower(average).AsInt16(), Vector128.WidenLower(c).AsInt16())),
            ClampToByte(AddHalfDifference(Vector128.WidenUpper(average).AsInt16(), Vector128.WidenUpper(c).AsInt16()))).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> AddHalfDifference(Vector128<short> a, Vector128<short> c)
    {
        // A negative difference gains 1 before the shift, which makes the shift round towards zero.
        var difference = a - c;
        return a + ((difference - (difference >> 15)) >> 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> ClampToByte(Vector128<short> v) => Vector128.Min(Vector128.Max(v, Vector128<short>.Zero), Vector128.Create((short)255));

    /// <summary>
    /// Finds the largest power of two blocks of tiles that all hold the same value and, if larger
    /// than one tile, subsamples <paramref name="image"/> in place to that size. Returns the bits.
    /// </summary>
    public static int OptimizeSampling(Span<uint> image, int fullWidth, int fullHeight, int bits, int maxBits)
    {
        int width = Vp8LEntropy.SubSampleSize(fullWidth, bits);
        int height = Vp8LEntropy.SubSampleSize(fullHeight, bits);
        int bestBits = bits;

        // Rows first.
        while (bestBits < maxBits)
        {
            int newSquare = 1 << (bestBits + 1 - bits);
            int square = 1 << (bestBits - bits);
            bool good = true;
            for (int y = 0; y + square < height; y += newSquare)
            {
                if (!image.Slice(y * width, width).SequenceEqual(image.Slice((y + square) * width, width)))
                {
                    good = false;
                    break;
                }
            }

            if (!good)
                break;
            bestBits++;
        }

        if (bestBits == bits)
            return bits;

        // Then columns.
        while (bestBits > bits)
        {
            int square = 1 << (bestBits - bits);
            bool good = true;
            for (int y = 0; good && y < height; y++)
            {
                for (int x = 0; good && x < width; x += square)
                {
                    int end = Math.Min(x + square, width);
                    for (int i = x + 1; i < end; i++)
                    {
                        if (image[y * width + i] != image[y * width + x])
                        {
                            good = false;
                            break;
                        }
                    }
                }
            }

            if (good)
                break;
            bestBits--;
        }

        if (bestBits == bits)
            return bits;

        int oldWidth = width;
        int step = 1 << (bestBits - bits);
        width = Vp8LEntropy.SubSampleSize(fullWidth, bestBits);
        height = Vp8LEntropy.SubSampleSize(fullHeight, bestBits);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
                image[y * width + x] = image[step * (y * oldWidth + x)];
        }

        return bestBits;
    }

    // ---------------------------------------------------------------------------------------
    // Cross-colour transform

    private struct Multipliers
    {
        public byte GreenToRed;
        public byte GreenToBlue;
        public byte RedToBlue;
    }

    /// <summary>
    /// Chooses colour multipliers for every tile, writes them to <paramref name="image"/> and
    /// applies them to <paramref name="argb"/>. Returns the tile bits after subsampling.
    /// </summary>
    public static int ColourSpaceTransform(int width, int height, int bits, int quality, Span<uint> argb, Span<uint> image)
    {
        int maxTileSize = 1 << bits;
        int tileXSize = Vp8LEntropy.SubSampleSize(width, bits);
        int tileYSize = Vp8LEntropy.SubSampleSize(height, bits);
        Span<uint> accumulatedRed = stackalloc uint[256];
        Span<uint> accumulatedBlue = stackalloc uint[256];
        Span<uint> histo = stackalloc uint[256];
        Span<ulong> slogRed = stackalloc ulong[256];
        Span<ulong> slogBlue = stackalloc ulong[256];
        accumulatedRed.Clear();
        accumulatedBlue.Clear();
        Multipliers previousX = default, previousY = default;
        for (int tileY = 0; tileY < tileYSize; tileY++)
        {
            for (int tileX = 0; tileX < tileXSize; tileX++)
            {
                int tileXOffset = tileX * maxTileSize;
                int tileYOffset = tileY * maxTileSize;
                int allXMax = Math.Min(tileXOffset + maxTileSize, width);
                int allYMax = Math.Min(tileYOffset + maxTileSize, height);
                int offset = tileY * tileXSize + tileX;
                if (tileY != 0)
                    previousY = ToMultipliers(image[offset - tileXSize]);

                var tile = argb[(tileYOffset * width + tileXOffset)..];
                int tileWidth = allXMax - tileXOffset;
                int tileHeight = allYMax - tileYOffset;
                // Every candidate of the tile is costed against the same accumulated histograms.
                var red = new Accumulated(accumulatedRed, slogRed);
                var blue = new Accumulated(accumulatedBlue, slogBlue);
                Multipliers best = default;
                best.GreenToRed = BestGreenToRed(tile, width, tileWidth, tileHeight, previousX, previousY, quality, red, histo);
                BestGreenRedToBlue(tile, width, tileWidth, tileHeight, previousX, previousY, quality, blue, histo, ref best);
                previousX = best;
                image[offset] = Black | ((uint)best.RedToBlue << 16) | ((uint)best.GreenToBlue << 8) | best.GreenToRed;

                for (int y = tileYOffset; y < allYMax; y++)
                    TransformColour(best, argb.Slice(y * width + tileXOffset, tileWidth));

                // Count what the backward references will not take care of.
                for (int y = tileYOffset; y < allYMax; y++)
                {
                    int ix = y * width + tileXOffset;
                    int ixEnd = ix + tileWidth;
                    for (; ix < ixEnd; ix++)
                    {
                        uint pix = argb[ix];
                        if (ix >= 2 && pix == argb[ix - 2] && pix == argb[ix - 1])
                            continue;
                        if (ix >= width + 2 && argb[ix - 2] == argb[ix - width - 2] && argb[ix - 1] == argb[ix - width - 1] && pix == argb[ix - width])
                            continue;
                        accumulatedRed[(int)((pix >> 16) & 0xFF)]++;
                        accumulatedBlue[(int)(pix & 0xFF)]++;
                    }
                }
            }
        }

        return OptimizeSampling(image, width, height, bits, MaxTransformBits);
    }

    private static Multipliers ToMultipliers(uint code) => new()
    {
        GreenToRed = (byte)code,
        GreenToBlue = (byte)(code >> 8),
        RedToBlue = (byte)(code >> 16)
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ColourTransformDelta(sbyte predictor, sbyte colour) => (predictor * colour) >> 5;

    private static void TransformColour(Multipliers m, Span<uint> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            uint argb = data[i];
            sbyte green = (sbyte)(argb >> 8);
            sbyte red = (sbyte)(argb >> 16);
            int newRed = red & 0xFF;
            int newBlue = (int)(argb & 0xFF);
            newRed -= ColourTransformDelta((sbyte)m.GreenToRed, green);
            newRed &= 0xFF;
            newBlue -= ColourTransformDelta((sbyte)m.GreenToBlue, green);
            newBlue -= ColourTransformDelta((sbyte)m.RedToBlue, red);
            newBlue &= 0xFF;
            data[i] = (argb & 0xFF00FF00u) | ((uint)newRed << 16) | (uint)newBlue;
        }
    }

    /// <summary>An accumulated histogram with its entropy terms from <see cref="Vp8LEntropy.PrepareCombined"/>.</summary>
    private readonly ref struct Accumulated
    {
        public readonly ReadOnlySpan<uint> Counts;
        public readonly ReadOnlySpan<ulong> SLog;
        public readonly ulong Total;
        public readonly uint Sum;

        public Accumulated(ReadOnlySpan<uint> counts, Span<ulong> slog)
        {
            Counts = counts;
            Vp8LEntropy.PrepareCombined(counts, slog, out Total, out Sum);
            SLog = slog;
        }
    }

    private static long CrossColourCost(in Accumulated accumulated, ReadOnlySpan<uint> counts) =>
        (long)Vp8LEntropy.CombinedShannonEntropy(counts, accumulated.Counts, accumulated.SLog, accumulated.Total, accumulated.Sum)
        + PredictionCostBias(counts, 3, 240);

    private static long RedCost(ReadOnlySpan<uint> tile, int stride, int tileWidth, int tileHeight, Multipliers previousX, Multipliers previousY,
        int greenToRed, in Accumulated accumulated, Span<uint> histo)
    {
        histo.Clear();
        for (int y = 0; y < tileHeight; y++)
            CollectRed(tile.Slice(y * stride, tileWidth), (sbyte)greenToRed, histo, Vector128.IsHardwareAccelerated);

        long cost = CrossColourCost(accumulated, histo);
        const long bonus = 3L << Vp8LEntropy.PrecisionBits;
        if ((byte)greenToRed == previousX.GreenToRed)
            cost -= bonus;
        if ((byte)greenToRed == previousY.GreenToRed)
            cost -= bonus;
        if (greenToRed == 0)
            cost -= bonus;
        return cost;
    }

    /// <summary>
    /// Counts into <paramref name="histo"/> (256 counts) the red each pixel of <paramref name="row"/>
    /// would keep with the multiplier <paramref name="greenToRed"/>: libwebp's
    /// VP8LCollectColorRedTransforms for one row. <paramref name="vectorised"/> works the values
    /// out four pixels a step; the counting stays a pixel at a time.
    /// </summary>
    internal static void CollectRed(ReadOnlySpan<uint> row, sbyte greenToRed, Span<uint> histo, bool vectorised)
    {
        histo = histo[..256];
        int x = 0;
        if (vectorised)
        {
            ref uint source = ref MemoryMarshal.GetReference(row);
            var multiplier = Vector128.Create((short)greenToRed);
            for (; x <= row.Length - Vector128<uint>.Count; x += Vector128<uint>.Count)
            {
                var pixels = Vector128.LoadUnsafe(ref source, (nuint)x);

                // Green, sign extended, in the low 16 bits of each pixel's lane: the product fits
                // 16 bits, and only the low byte of the difference is kept.
                var green = ((pixels.AsInt32() << 16) >> 24).AsInt16();
                var red = (pixels >> 16).AsInt16() - ((green * multiplier) >> 5);
                uint four = Vector128.Shuffle(red.AsByte(), Vector128.Create((byte)0, 4, 8, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80)).AsUInt32().ToScalar();
                histo[(int)(four & 0xFF)]++;
                histo[(int)(four >> 8 & 0xFF)]++;
                histo[(int)(four >> 16 & 0xFF)]++;
                histo[(int)(four >> 24)]++;
            }
        }

        for (; x < row.Length; x++)
        {
            uint argb = row[x];
            int newRed = (int)(argb >> 16) - ColourTransformDelta(greenToRed, (sbyte)(argb >> 8));
            histo[newRed & 0xFF]++;
        }
    }

    /// <summary>
    /// As <see cref="CollectRed"/>, for the blue each pixel would keep with the multipliers
    /// <paramref name="greenToBlue"/> and <paramref name="redToBlue"/>: libwebp's
    /// VP8LCollectColorBlueTransforms for one row.
    /// </summary>
    internal static void CollectBlue(ReadOnlySpan<uint> row, sbyte greenToBlue, sbyte redToBlue, Span<uint> histo, bool vectorised)
    {
        histo = histo[..256];
        int x = 0;
        if (vectorised)
        {
            ref uint source = ref MemoryMarshal.GetReference(row);
            var greenMultiplier = Vector128.Create((short)greenToBlue);
            var redMultiplier = Vector128.Create((short)redToBlue);
            for (; x <= row.Length - Vector128<uint>.Count; x += Vector128<uint>.Count)
            {
                var pixels = Vector128.LoadUnsafe(ref source, (nuint)x);
                var green = ((pixels.AsInt32() << 16) >> 24).AsInt16();
                var red = ((pixels.AsInt32() << 8) >> 24).AsInt16();
                var blue = pixels.AsInt16() - ((green * greenMultiplier) >> 5) - ((red * redMultiplier) >> 5);
                uint four = Vector128.Shuffle(blue.AsByte(), Vector128.Create((byte)0, 4, 8, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80)).AsUInt32().ToScalar();
                histo[(int)(four & 0xFF)]++;
                histo[(int)(four >> 8 & 0xFF)]++;
                histo[(int)(four >> 16 & 0xFF)]++;
                histo[(int)(four >> 24)]++;
            }
        }

        for (; x < row.Length; x++)
        {
            uint argb = row[x];
            int newBlue = (int)(argb & 0xFF);
            newBlue -= ColourTransformDelta(greenToBlue, (sbyte)(argb >> 8));
            newBlue -= ColourTransformDelta(redToBlue, (sbyte)(argb >> 16));
            histo[newBlue & 0xFF]++;
        }
    }

    private static byte BestGreenToRed(ReadOnlySpan<uint> tile, int stride, int tileWidth, int tileHeight, Multipliers previousX, Multipliers previousY,
        int quality, in Accumulated accumulated, Span<uint> histo)
    {
        int maxIters = 4 + ((7 * quality) >> 8);
        int best = 0;
        long bestDiff = RedCost(tile, stride, tileWidth, tileHeight, previousX, previousY, best, accumulated, histo);
        for (int iter = 0; iter < maxIters; iter++)
        {
            // The multiplier is 3.5 fixed point, so 32 is 1.0.
            int delta = 32 >> iter;
            for (int offset = -delta; offset <= delta; offset += 2 * delta)
            {
                int candidate = offset + best;
                long diff = RedCost(tile, stride, tileWidth, tileHeight, previousX, previousY, candidate, accumulated, histo);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    best = candidate;
                }
            }
        }

        return (byte)(best & 0xFF);
    }

    private static long BlueCost(ReadOnlySpan<uint> tile, int stride, int tileWidth, int tileHeight, Multipliers previousX, Multipliers previousY,
        int greenToBlue, int redToBlue, in Accumulated accumulated, Span<uint> histo)
    {
        histo.Clear();
        for (int y = 0; y < tileHeight; y++)
            CollectBlue(tile.Slice(y * stride, tileWidth), (sbyte)greenToBlue, (sbyte)redToBlue, histo, Vector128.IsHardwareAccelerated);

        long cost = CrossColourCost(accumulated, histo);
        const long bonus = 3L << Vp8LEntropy.PrecisionBits;
        if ((byte)greenToBlue == previousX.GreenToBlue)
            cost -= bonus;
        if ((byte)greenToBlue == previousY.GreenToBlue)
            cost -= bonus;
        if ((byte)redToBlue == previousX.RedToBlue)
            cost -= bonus;
        if ((byte)redToBlue == previousY.RedToBlue)
            cost -= bonus;
        if (greenToBlue == 0)
            cost -= bonus;
        if (redToBlue == 0)
            cost -= bonus;
        return cost;
    }

    private static void BestGreenRedToBlue(ReadOnlySpan<uint> tile, int stride, int tileWidth, int tileHeight, Multipliers previousX, Multipliers previousY,
        int quality, in Accumulated accumulated, Span<uint> histo, ref Multipliers best)
    {
        ReadOnlySpan<sbyte> offsets = [0, -1, 0, 1, -1, 0, 1, 0, -1, -1, -1, 1, 1, -1, 1, 1];
        ReadOnlySpan<byte> deltas = [16, 16, 8, 4, 2, 2, 2];
        int iters = quality < 25 ? 1 : quality > 50 ? deltas.Length : 4;
        int greenToBlueBest = 0, redToBlueBest = 0;
        long bestDiff = BlueCost(tile, stride, tileWidth, tileHeight, previousX, previousY, 0, 0, accumulated, histo);

        // The search comes back to pairs it has costed: the steps repeat (16 twice, 2 three
        // times), so a round that moved nothing is followed by the same round again. A pair
        // costed before cannot win now, since it did not beat a best that has only got better
        // since, so it is skipped. The best moves within a round as well as between rounds, so
        // on noisy tiles a multiplier can travel past 64 from 0; a pair out there is costed
        // without being remembered.
        const int seenSide = 128;
        Span<ulong> seen = stackalloc ulong[seenSide * seenSide / 64];
        seen.Clear();
        seen[(64 * seenSide + 64) >> 6] |= 1UL << ((64 * seenSide + 64) & 63);
        for (int iter = 0; iter < iters; iter++)
        {
            int delta = deltas[iter];
            for (int axis = 0; axis < 8; axis++)
            {
                int greenToBlue = offsets[2 * axis] * delta + greenToBlueBest;
                int redToBlue = offsets[2 * axis + 1] * delta + redToBlueBest;
                if ((uint)(greenToBlue + 64) < seenSide && (uint)(redToBlue + 64) < seenSide)
                {
                    int pair = (greenToBlue + 64) * seenSide + redToBlue + 64;
                    if ((seen[pair >> 6] >> (pair & 63) & 1) != 0)
                        continue;
                    seen[pair >> 6] |= 1UL << (pair & 63);
                }

                long diff = BlueCost(tile, stride, tileWidth, tileHeight, previousX, previousY, greenToBlue, redToBlue, accumulated, histo);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    greenToBlueBest = greenToBlue;
                    redToBlueBest = redToBlue;
                }

                if (quality < 25 && iter == 4)
                    break;
            }

            if (delta == 2 && greenToBlueBest == 0 && redToBlueBest == 0)
                break;
        }

        best.GreenToBlue = (byte)(greenToBlueBest & 0xFF);
        best.RedToBlue = (byte)(redToBlueBest & 0xFF);
    }
}
