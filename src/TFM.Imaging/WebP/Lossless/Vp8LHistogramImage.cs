// Builds the entropy image of a VP8L stream: one histogram per tile, clustered by entropy bin,
// stochastic and greedy merging, then each tile remapped to its cheapest cluster. A port of
// VP8LGetHistoImageSymbols and its helpers in libwebp's src/enc/histogram_enc.c (BSD-3-Clause,
// see THIRD-PARTY-NOTICES.txt). With low effort (method 0) the bins are of the literal cost alone
// and each bin is merged outright, and when that ran there is no stochastic or greedy merging.

using System.Buffers;

namespace TFM.Imaging.WebP.Lossless;

/// <summary>Two histograms that would be cheaper merged, and what merging them costs.</summary>
internal struct HistogramPair
{
    public int Index1;
    public int Index2;
    public long CostDiff;
    public ulong CostCombo;
    public FiveCosts Costs;
}

internal static class Vp8LHistogramImage
{
    private const int NumPartitions = 4;
    private const int BinSize = NumPartitions * NumPartitions * NumPartitions;
    private const int MaxHistoGreedy = 100;
    private const int MaxCombineFailures = 32;

    /// <summary>
    /// Clusters the per-tile histograms of <paramref name="refs"/> into <paramref name="image"/>
    /// and writes each tile's cluster number to <paramref name="symbols"/>.
    /// </summary>
    public static void Build(int xsize, int ysize, Vp8LBackwardRefs refs, int quality, bool lowEffort, int histoBits, int cacheBits,
        Vp8LHistogramSet image, Vp8LHistogram scratch, Span<uint> symbols)
    {
        int histoXSize = Vp8LEntropy.SubSampleSize(xsize, histoBits);
        int histoYSize = Vp8LEntropy.SubSampleSize(ysize, histoBits);
        int rawSize = histoXSize * histoYSize;
        using var original = new Vp8LHistogramSet(rawSize, cacheBits);
        bool[] empty = ArrayPool<bool>.Shared.Rent(rawSize);
        try
        {
            BuildTiles(xsize, histoBits, refs, original);
            CopyAndAnalyze(original, image, empty);

            // Not for few histograms (the bins would be sparse) nor at quality 100.
            int numBins = lowEffort ? NumPartitions : BinSize;
            bool entropyCombine = image.Size > numBins * 2 && quality < 100;
            if (entropyCombine)
            {
                AnalyzeEntropyBin(image, lowEffort);
                CombineEntropyBin(image, scratch, CombineCostFactor(rawSize, quality), lowEffort);
            }

            if (!lowEffort || !entropyCombine)
            {
                // A cubic ramp from 1 to 100 with quality.
                int thresholdSize = (int)(1 + Vp8LEntropy.DivRound((long)quality * quality * quality * (MaxHistoGreedy - 1), 100 * 100 * 100));
                if (CombineStochastic(image, thresholdSize))
                    CombineGreedy(image);
            }

            Remap(original, empty, image, symbols[..rawSize]);
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(empty);
        }
    }

    private static void BuildTiles(int xsize, int histoBits, Vp8LBackwardRefs refs, Vp8LHistogramSet set)
    {
        int histoXSize = Vp8LEntropy.SubSampleSize(xsize, histoBits);
        set.Clear();
        int x = 0, y = 0;
        foreach (ref readonly var v in refs.Span)
        {
            set.Histograms[(y >> histoBits) * histoXSize + (x >> histoBits)].Add(v, 0);
            x += v.Length;
            while (x >= xsize)
            {
                x -= xsize;
                y++;
            }
        }
    }

    /// <summary>Costs each tile's histogram and copies the non-empty ones into <paramref name="image"/>.</summary>
    private static void CopyAndAnalyze(Vp8LHistogramSet original, Vp8LHistogramSet image, Span<bool> empty)
    {
        image.Size = 0;
        for (int i = 0; i < original.MaxSize; i++)
        {
            var histo = original.Histograms[i];
            histo.ComputeCost();
            bool used = false;
            for (int k = 0; k < 5; k++)
                used |= histo.IsUsed[k];
            empty[i] = !used;
            if (!used)
                continue;
            image.Histograms[image.Size].CopyFrom(histo);
            image.Size++;
        }
    }

    /// <summary>Bins each histogram by its literal cost and, unless <paramref name="lowEffort"/>, its red and blue costs.</summary>
    private static void AnalyzeEntropyBin(Vp8LHistogramSet image, bool lowEffort)
    {
        ulong literalMax = 0, literalMin = ulong.MaxValue;
        ulong redMax = 0, redMin = ulong.MaxValue;
        ulong blueMax = 0, blueMin = ulong.MaxValue;
        for (int i = 0; i < image.Size; i++)
        {
            var h = image.Histograms[i];
            literalMax = Math.Max(literalMax, h.Costs[Vp8LHistogram.LiteralIndex]);
            literalMin = Math.Min(literalMin, h.Costs[Vp8LHistogram.LiteralIndex]);
            redMax = Math.Max(redMax, h.Costs[Vp8LHistogram.RedIndex]);
            redMin = Math.Min(redMin, h.Costs[Vp8LHistogram.RedIndex]);
            blueMax = Math.Max(blueMax, h.Costs[Vp8LHistogram.BlueIndex]);
            blueMin = Math.Min(blueMin, h.Costs[Vp8LHistogram.BlueIndex]);
        }

        for (int i = 0; i < image.Size; i++)
        {
            var h = image.Histograms[i];
            int bin = BinIdForEntropy(literalMin, literalMax, h.Costs[Vp8LHistogram.LiteralIndex]);
            if (!lowEffort)
            {
                bin = bin * NumPartitions + BinIdForEntropy(redMin, redMax, h.Costs[Vp8LHistogram.RedIndex]);
                bin = bin * NumPartitions + BinIdForEntropy(blueMin, blueMax, h.Costs[Vp8LHistogram.BlueIndex]);
            }

            h.BinId = bin;
        }
    }

    private static int BinIdForEntropy(ulong min, ulong max, ulong value)
    {
        ulong range = max - min;
        if (range == 0)
            return 0;
        ulong delta = value - min;
        return (int)((NumPartitions - 1e-6) * delta / range);
    }

    private static int CombineCostFactor(int histoSize, int quality)
    {
        int factor = 16;
        if (quality < 90)
        {
            if (histoSize > 256)
                factor /= 2;
            if (histoSize > 512)
                factor /= 2;
            if (histoSize > 1024)
                factor /= 2;
            if (quality <= 50)
                factor /= 2;
        }

        return factor;
    }

    /// <summary>
    /// Merges histograms of the same entropy bin where that saves bits, or, with
    /// <paramref name="lowEffort"/>, all of each bin without costing the merge.
    /// </summary>
    private static void CombineEntropyBin(Vp8LHistogramSet image, Vp8LHistogram combo, int combineCostFactor, bool lowEffort)
    {
        var histograms = image.Histograms;
        Span<short> first = stackalloc short[BinSize];
        Span<ushort> failures = stackalloc ushort[BinSize];
        first.Fill(-1);
        failures.Clear();

        for (int idx = 0; idx < image.Size;)
        {
            int bin = histograms[idx].BinId;
            int f = first[bin];
            if (f == -1)
            {
                first[bin] = (short)idx;
                idx++;
                continue;
            }

            if (lowEffort)
            {
                Add(histograms[idx], histograms[f], histograms[f]);
                image.Remove(idx);
                continue;
            }

            long threshold = -Vp8LEntropy.DivRound((long)histograms[idx].BitCost * combineCostFactor, 100);
            if (!AddEval(histograms[f], histograms[idx], combo, threshold))
            {
                idx++;
                continue;
            }

            // Merge only if the result is trivial or both were already non-trivial; for some
            // images that rarely holds, so after enough failures merge regardless.
            bool tryCombine = combo.TrivialSymbol[Vp8LHistogram.RedIndex] != Vp8LEntropy.NonTrivialSymbol &&
                combo.TrivialSymbol[Vp8LHistogram.BlueIndex] != Vp8LEntropy.NonTrivialSymbol &&
                combo.TrivialSymbol[Vp8LHistogram.AlphaIndex] != Vp8LEntropy.NonTrivialSymbol;
            if (!tryCombine)
                tryCombine = HasNonTrivialColour(histograms[idx]) && HasNonTrivialColour(histograms[f]);

            if (tryCombine || failures[bin] >= MaxCombineFailures)
            {
                (combo, histograms[f]) = (histograms[f], combo);
                image.Remove(idx);
            }
            else
            {
                failures[bin]++;
                idx++;
            }
        }

        if (lowEffort)
        {
            // The merges were not costed: cost what is left.
            for (int idx = 0; idx < image.Size; idx++)
                histograms[idx].ComputeCost();
        }
    }

    private static bool HasNonTrivialColour(Vp8LHistogram h) =>
        h.TrivialSymbol[Vp8LHistogram.RedIndex] == Vp8LEntropy.NonTrivialSymbol ||
        h.TrivialSymbol[Vp8LHistogram.BlueIndex] == Vp8LEntropy.NonTrivialSymbol ||
        h.TrivialSymbol[Vp8LHistogram.AlphaIndex] == Vp8LEntropy.NonTrivialSymbol;

    /// <summary>
    /// Merges random pairs, keeping the best few candidates in a small queue. Returns whether few
    /// enough histograms remain for the greedy pass to finish the job.
    /// </summary>
    private static bool CombineStochastic(Vp8LHistogramSet image, int minClusterSize)
    {
        if (image.Size < minClusterSize)
            return true;

        const int queueSize = 9;
        var queue = new HistogramPair[queueSize + 1];
        int count = 0;
        var histograms = image.Histograms;
        uint seed = 1;
        int triesWithNoSuccess = 0;
        int outerIters = image.Size;
        int numTriesNoSuccess = outerIters / 2;

        for (int iter = 0; iter < outerIters && image.Size >= minClusterSize && ++triesWithNoSuccess < numTriesNoSuccess; iter++)
        {
            long bestCost = count == 0 ? 0 : queue[0].CostDiff;
            uint randRange = (uint)((image.Size - 1) * image.Size);
            int numTries = image.Size / 2;

            for (int j = 0; image.Size >= 2 && j < numTries; j++)
            {
                seed = (uint)((ulong)seed * 48271u % 2147483647u);
                uint tmp = seed % randRange;
                uint idx1 = tmp / (uint)(image.Size - 1);
                uint idx2 = tmp % (uint)(image.Size - 1);
                if (idx2 >= idx1)
                    idx2++;

                long cost = Push(queue, ref count, queueSize, histograms, (int)idx1, (int)idx2, bestCost);
                if (cost < 0)
                {
                    bestCost = cost;
                    if (count == queueSize)
                        break;
                }
            }

            if (count == 0)
                continue;

            int best1 = queue[0].Index1, best2 = queue[0].Index2;
            Add(histograms[best2], histograms[best1], histograms[best1]);
            SetCost(histograms[best1], queue[0].CostCombo, queue[0].Costs);
            image.Remove(best2);

            for (int j = 0; j < count;)
            {
                ref var p = ref queue[j];
                bool firstIsBest = p.Index1 == best1 || p.Index1 == best2;
                bool secondIsBest = p.Index2 == best1 || p.Index2 == best2;
                if (firstIsBest && secondIsBest)
                {
                    p = queue[--count];
                    continue;
                }

                if (firstIsBest || secondIsBest)
                {
                    FixPair(best2, best1, ref p);
                    if (!UpdatePair(histograms[p.Index1], histograms[p.Index2], 0, ref p))
                    {
                        p = queue[--count];
                        continue;
                    }
                }

                FixPair(image.Size, best2, ref p);
                UpdateHead(queue, j);
                j++;
            }

            triesWithNoSuccess = 0;
        }

        return image.Size <= minClusterSize;
    }

    /// <summary>Repeatedly merges the pair that saves the most until no pair saves anything.</summary>
    private static void CombineGreedy(Vp8LHistogramSet image)
    {
        int size = image.Size;
        int capacity = size * size;
        var queue = ArrayPool<HistogramPair>.Shared.Rent(capacity + 1);
        try
        {
            int count = 0;
            var histograms = image.Histograms;
            for (int i = 0; i < size; i++)
            {
                for (int j = i + 1; j < size; j++)
                    Push(queue, ref count, capacity, histograms, i, j, 0);
            }

            while (count > 0)
            {
                int idx1 = queue[0].Index1, idx2 = queue[0].Index2;
                Add(histograms[idx2], histograms[idx1], histograms[idx1]);
                SetCost(histograms[idx1], queue[0].CostCombo, queue[0].Costs);
                image.Remove(idx2);

                for (int i = 0; i < count;)
                {
                    ref var p = ref queue[i];
                    if (p.Index1 == idx1 || p.Index2 == idx1 || p.Index1 == idx2 || p.Index2 == idx2)
                    {
                        p = queue[--count];
                    }
                    else
                    {
                        FixPair(image.Size, idx2, ref p);
                        UpdateHead(queue, i);
                        i++;
                    }
                }

                for (int i = 0; i < image.Size; i++)
                {
                    if (i != idx1)
                        Push(queue, ref count, capacity, histograms, idx1, i, 0);
                }
            }
        }
        finally
        {
            ArrayPool<HistogramPair>.Shared.Return(queue);
        }
    }

    /// <summary>Assigns every tile to the cluster it adds the least cost to, then rebuilds the clusters from the tiles.</summary>
    private static void Remap(Vp8LHistogramSet input, ReadOnlySpan<bool> empty, Vp8LHistogramSet output, Span<uint> symbols)
    {
        var inHisto = input.Histograms;
        var outHisto = output.Histograms;
        int inSize = output.MaxSize;
        int outSize = output.Size;
        if (outSize > 1)
        {
            for (int i = 0; i < inSize; i++)
            {
                if (empty[i])
                {
                    symbols[i] = symbols[i - 1];
                    continue;
                }

                int bestOut = 0;
                long bestBits = long.MaxValue;
                for (int k = 0; k < outSize; k++)
                {
                    if (AddThresh(outHisto[k], inHisto[i], bestBits, out long cost))
                    {
                        bestBits = cost;
                        bestOut = k;
                    }
                }

                symbols[i] = (uint)bestOut;
            }
        }
        else
        {
            symbols[..inSize].Clear();
        }

        output.Clear();
        output.Size = outSize;
        for (int i = 0; i < inSize; i++)
        {
            if (empty[i])
                continue;
            var target = outHisto[(int)symbols[i]];
            Add(inHisto[i], target, target);
        }
    }

    // ---------------------------------------------------------------------------------------
    // Pair queue

    private static long Push(HistogramPair[] queue, ref int count, int maxSize, Vp8LHistogram[] histograms, int idx1, int idx2, long threshold)
    {
        if (count == maxSize)
            return 0;
        if (idx1 > idx2)
            (idx1, idx2) = (idx2, idx1);
        var pair = new HistogramPair { Index1 = idx1, Index2 = idx2 };
        if (!UpdatePair(histograms[idx1], histograms[idx2], threshold, ref pair))
            return 0;
        queue[count++] = pair;
        UpdateHead(queue, count - 1);
        return pair.CostDiff;
    }

    private static void UpdateHead(HistogramPair[] queue, int at)
    {
        if (queue[at].CostDiff < queue[0].CostDiff)
            (queue[0], queue[at]) = (queue[at], queue[0]);
    }

    private static void FixPair(int bad, int good, ref HistogramPair pair)
    {
        if (pair.Index1 == bad)
            pair.Index1 = good;
        if (pair.Index2 == bad)
            pair.Index2 = good;
        if (pair.Index1 > pair.Index2)
            (pair.Index1, pair.Index2) = (pair.Index2, pair.Index1);
    }

    private static bool UpdatePair(Vp8LHistogram h1, Vp8LHistogram h2, long threshold, ref HistogramPair pair)
    {
        ulong sum = h1.BitCost + h2.BitCost;
        SaturateAdd(sum, ref threshold);
        if (!CombinedHistogramEntropy(h1, h2, threshold, out pair.CostCombo, ref pair.Costs))
            return false;
        pair.CostDiff = (long)pair.CostCombo - (long)sum;
        return true;
    }

    // ---------------------------------------------------------------------------------------
    // Combining

    private static void SaturateAdd(ulong a, ref long b)
    {
        if (b < 0 || (long)a <= long.MaxValue - b)
            b += (long)a;
        else
            b = long.MaxValue;
    }

    private static ulong CombinedEntropy(Vp8LHistogram h1, Vp8LHistogram h2, int index)
    {
        bool used1 = h1.IsUsed[index], used2 = h2.IsUsed[index];
        bool trivial = h1.TrivialSymbol[index] != Vp8LEntropy.NonTrivialSymbol && h1.TrivialSymbol[index] == h2.TrivialSymbol[index];
        if (trivial || !used1 || !used2)
            return used1 ? h1.Costs[index] : h2.Costs[index];

        Vp8LEntropy.CombinedEntropyUnrefined(h1.Population(index), h2.Population(index), out var entropy, out var streaks);
        return Vp8LEntropy.Refine(entropy) + Vp8LEntropy.FinalHuffmanCost(streaks);
    }

    /// <summary>The cost of a + b, or false as soon as it reaches <paramref name="thresholdIn"/>.</summary>
    private static bool CombinedHistogramEntropy(Vp8LHistogram a, Vp8LHistogram b, long thresholdIn, out ulong cost, ref FiveCosts costs)
    {
        cost = 0;
        if (thresholdIn <= 0)
            return false;
        ulong threshold = (ulong)thresholdIn;
        for (int i = 0; i < 5; i++)
        {
            costs[i] = CombinedEntropy(a, b, i);
            cost += costs[i];
            if (cost >= threshold)
                return false;
        }

        return true;
    }

    /// <summary>output = a + b when C(a + b) - C(a) - C(b) is below <paramref name="threshold"/>.</summary>
    private static bool AddEval(Vp8LHistogram a, Vp8LHistogram b, Vp8LHistogram output, long threshold)
    {
        ulong sum = a.BitCost + b.BitCost;
        SaturateAdd(sum, ref threshold);
        FiveCosts costs = default;
        if (!CombinedHistogramEntropy(a, b, threshold, out ulong cost, ref costs))
            return false;
        Add(a, b, output);
        SetCost(output, cost, costs);
        return true;
    }

    /// <summary>C(a + b) - C(a), when below <paramref name="threshold"/>.</summary>
    private static bool AddThresh(Vp8LHistogram a, Vp8LHistogram b, long threshold, out long result)
    {
        result = 0;
        SaturateAdd(a.BitCost, ref threshold);
        FiveCosts costs = default;
        if (!CombinedHistogramEntropy(a, b, threshold, out ulong cost, ref costs))
            return false;
        result = (long)cost - (long)a.BitCost;
        return true;
    }

    private static void SetCost(Vp8LHistogram h, ulong bitCost, in FiveCosts costs)
    {
        h.BitCost = bitCost;
        h.Costs = costs;
    }

    /// <summary>output = h1 + h2, skipping codes a histogram does not use; <paramref name="output"/> may be <paramref name="h2"/>.</summary>
    private static void Add(Vp8LHistogram h1, Vp8LHistogram h2, Vp8LHistogram output)
    {
        for (int i = 0; i < 5; i++)
        {
            var p1 = h1.Population(i);
            var p2 = h2.Population(i);
            var po = output.Population(i);
            if (ReferenceEquals(h2, output))
            {
                if (h1.IsUsed[i])
                {
                    if (output.IsUsed[i])
                        AddTo(p1, po);
                    else
                        p1.CopyTo(po);
                }
            }
            else if (h1.IsUsed[i])
            {
                if (h2.IsUsed[i])
                {
                    for (int k = 0; k < po.Length; k++)
                        po[k] = p1[k] + p2[k];
                }
                else
                {
                    p1.CopyTo(po);
                }
            }
            else if (h2.IsUsed[i])
            {
                p2.CopyTo(po);
            }
            else
            {
                po.Clear();
            }
        }

        for (int i = 0; i < 5; i++)
        {
            output.TrivialSymbol[i] = h1.TrivialSymbol[i] == h2.TrivialSymbol[i] ? h1.TrivialSymbol[i] : Vp8LEntropy.NonTrivialSymbol;
            output.IsUsed[i] = h1.IsUsed[i] || h2.IsUsed[i];
        }
    }

    private static void AddTo(ReadOnlySpan<uint> a, Span<uint> output)
    {
        for (int k = 0; k < output.Length; k++)
            output[k] += a[k];
    }
}
