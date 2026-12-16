// Improves LZ77 references by finding the cheapest path through the hash chain's matches under
// a cost model built from a first set of references, similar to Zopfli. A port of libwebp's
// src/enc/backward_references_cost_enc.c (BSD-3-Clause, see THIRD-PARTY-NOTICES.txt). The
// linked list of cost intervals lives in a fixed array of at most 500 entries addressed by
// index, where libwebp uses pointers and a free list; which slot holds an interval does not
// change any decision.

using System.Buffers;

namespace TFM.Imaging.WebP.Lossless;

internal static class Vp8LBackwardRefsCost
{
    private const int MaxLength = Vp8LBackwardRefs.MaxLength;
    private const int CostCacheIntervalSizeMax = 500;
    private const int SkipDistance = 10;

    /// <summary>Bit costs per symbol (scaled by 2^23) from the population of a first set of references.</summary>
    private sealed class CostModel : IDisposable
    {
        // One pooled array: alpha, red and blue (256 each), the distance codes, then the literals.
        private const int RedAt = 256, BlueAt = 512, DistanceAt = 768, LiteralAt = DistanceAt + Vp8LEntropy.DistanceCodes;
        private uint[]? _costs;

        public CostModel(int xsize, int cacheBits, Vp8LBackwardRefs refs)
        {
            int literals = Vp8LEntropy.NumCodes(cacheBits);
            _costs = ArrayPool<uint>.Shared.Rent(LiteralAt + literals);
            using var owned = new Vp8LOwnedHistogram(cacheBits);
            var histo = owned.Histogram;
            histo.AddAll(refs, xsize);
            ToBitEstimates(histo.Literal, _costs.AsSpan(LiteralAt, literals));
            ToBitEstimates(histo.Red, _costs.AsSpan(RedAt, 256));
            ToBitEstimates(histo.Blue, _costs.AsSpan(BlueAt, 256));
            ToBitEstimates(histo.Alpha, _costs.AsSpan(0, 256));
            ToBitEstimates(histo.Distance, _costs.AsSpan(DistanceAt, Vp8LEntropy.DistanceCodes));
        }

        public void Dispose()
        {
            if (_costs is not null)
                ArrayPool<uint>.Shared.Return(_costs);
            _costs = null;
        }

        private static void ToBitEstimates(ReadOnlySpan<uint> counts, Span<uint> output)
        {
            uint sum = 0;
            int nonzeros = 0;
            foreach (uint c in counts)
            {
                sum += c;
                if (c > 0)
                    nonzeros++;
            }

            if (nonzeros <= 1)
            {
                output.Clear();
                return;
            }

            uint logSum = Vp8LEntropy.FastLog2(sum);
            for (int i = 0; i < counts.Length; i++)
                output[i] = logSum - Vp8LEntropy.FastLog2(counts[i]);
        }

        public long LiteralCost(uint v)
        {
            uint[] costs = _costs!;
            return (long)costs[v >> 24] + costs[RedAt + ((v >> 16) & 0xFF)] + costs[LiteralAt + ((v >> 8) & 0xFF)] + costs[BlueAt + (v & 0xFF)];
        }

        public long CacheCost(int index) => _costs![LiteralAt + Vp8LEntropy.LiteralCodes + Vp8LEntropy.LengthCodes + index];

        public long LengthCost(int length)
        {
            Vp8LEntropy.PrefixEncodeBits(length, out int code, out int extraBits);
            return _costs![LiteralAt + Vp8LEntropy.LiteralCodes + code] + ((long)extraBits << Vp8LEntropy.PrecisionBits);
        }

        public long DistanceCost(int distanceCode)
        {
            Vp8LEntropy.PrefixEncodeBits(distanceCode, out int code, out int extraBits);
            return _costs![DistanceAt + code] + ((long)extraBits << Vp8LEntropy.PrecisionBits);
        }
    }

    /// <summary>
    /// Replaces <paramref name="destination"/> by the cheapest parse of <paramref name="argb"/>
    /// through the matches in <paramref name="chain"/>, costed by a model of <paramref name="source"/>.
    /// </summary>
    public static void TraceBackwards(int xsize, int ysize, ReadOnlySpan<uint> argb, int cacheBits, ReadOnlySpan<uint> chain,
        Vp8LBackwardRefs source, Vp8LBackwardRefs destination)
    {
        int count = xsize * ysize;
        ushort[] distArray = ArrayPool<ushort>.Shared.Rent(count);
        try
        {
            var dist = distArray.AsSpan(0, count);
            DistanceOnly(xsize, ysize, argb, cacheBits, chain, source, distArray);

            // Walk the chosen lengths back from the end, packing the path at the end of the array.
            int pathStart = count;
            int cur = count - 1;
            while (cur >= 0)
            {
                int k = dist[cur];
                dist[--pathStart] = (ushort)k;
                cur -= k;
            }

            FollowChosenPath(argb, cacheBits, dist[pathStart..], chain, destination);
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(distArray);
        }
    }

    private static void DistanceOnly(int xsize, int ysize, ReadOnlySpan<uint> argb, int cacheBits, ReadOnlySpan<uint> chain,
        Vp8LBackwardRefs refs, ushort[] distArray)
    {
        int count = xsize * ysize;
        var dist = distArray.AsSpan(0, count);
        using var model = new CostModel(xsize, cacheBits, refs);
        uint[]? cacheArray = null;
        try
        {
            Span<uint> cache = default;
            int cacheShift = 32 - cacheBits;
            if (cacheBits > 0)
            {
                cacheArray = ArrayPool<uint>.Shared.Rent(1 << cacheBits);
                cache = cacheArray.AsSpan(0, 1 << cacheBits);
                cache.Clear();
            }

            using var manager = new CostManager(distArray, count, model);
            int offsetPrevious = -1, lengthPrevious = -1;
            long offsetCost = -1;
            int firstOffsetIsConstant = -1;
            int reach = 0;

            dist[0] = 0;
            AddLiteral(argb, cache, cacheShift, model, 0, 0, manager.Costs, dist);

            for (int i = 1; i < count; i++)
            {
                long previousCost = manager.Costs[i - 1];
                int offset = Vp8LBackwardRefs.ChainOffset(chain, i);
                int len = Vp8LBackwardRefs.ChainLength(chain, i);

                AddLiteral(argb, cache, cacheShift, model, i, previousCost, manager.Costs, dist);

                if (len >= 2)
                {
                    if (offset != offsetPrevious)
                    {
                        int code = Vp8LBackwardRefs.DistanceToPlaneCode(xsize, offset);
                        offsetCost = model.DistanceCost(code);
                        firstOffsetIsConstant = 1;
                        manager.PushInterval(previousCost + offsetCost, i, len);
                    }
                    else
                    {
                        // The same offset as the previous pixel: its matches are already
                        // covered up to the previous reach, except past a maximal length.
                        if (firstOffsetIsConstant != 0)
                        {
                            reach = i - 1 + lengthPrevious - 1;
                            firstOffsetIsConstant = 0;
                        }

                        if (i + len - 1 > reach)
                        {
                            int lenJ = 0;
                            int j;
                            for (j = i; j <= reach; j++)
                            {
                                int offsetJ = Vp8LBackwardRefs.ChainOffset(chain, j + 1);
                                lenJ = Vp8LBackwardRefs.ChainLength(chain, j + 1);
                                if (offsetJ != offset)
                                {
                                    lenJ = Vp8LBackwardRefs.ChainLength(chain, j);
                                    break;
                                }
                            }

                            manager.UpdateCostAtIndex(j - 1, false);
                            manager.UpdateCostAtIndex(j, false);
                            manager.PushInterval(manager.Costs[j - 1] + offsetCost, j, lenJ);
                            reach = j + lenJ - 1;
                        }
                    }
                }

                manager.UpdateCostAtIndex(i, true);
                offsetPrevious = offset;
                lengthPrevious = len;
            }
        }
        finally
        {
            if (cacheArray is not null)
                ArrayPool<uint>.Shared.Return(cacheArray);
        }
    }

    private static void AddLiteral(ReadOnlySpan<uint> argb, Span<uint> cache, int cacheShift, CostModel model, int index, long previousCost,
        Span<long> costs, Span<ushort> dist)
    {
        long cost = previousCost;
        uint colour = argb[index];
        int key = cache.IsEmpty ? -1 : Vp8LBackwardRefs.HashPix(colour, cacheShift);
        if (key >= 0 && cache[key] == colour)
        {
            cost += Vp8LEntropy.DivRound(model.CacheCost(key) * 68, 100);
        }
        else
        {
            if (key >= 0)
                cache[key] = colour;
            cost += Vp8LEntropy.DivRound(model.LiteralCost(colour) * 82, 100);
        }

        if (costs[index] > cost)
        {
            costs[index] = cost;
            dist[index] = 1;
        }
    }

    private static void FollowChosenPath(ReadOnlySpan<uint> argb, int cacheBits, ReadOnlySpan<ushort> path, ReadOnlySpan<uint> chain, Vp8LBackwardRefs refs)
    {
        uint[]? cacheArray = null;
        try
        {
            Span<uint> cache = default;
            int cacheShift = 32 - cacheBits;
            if (cacheBits > 0)
            {
                cacheArray = ArrayPool<uint>.Shared.Rent(1 << cacheBits);
                cache = cacheArray.AsSpan(0, 1 << cacheBits);
                cache.Clear();
            }

            refs.Clear();
            int i = 0;
            foreach (int len in path)
            {
                if (len != 1)
                {
                    refs.Add(PixOrCopy.Copy(Vp8LBackwardRefs.ChainOffset(chain, i), len));
                    if (!cache.IsEmpty)
                    {
                        for (int k = 0; k < len; k++)
                            cache[Vp8LBackwardRefs.HashPix(argb[i + k], cacheShift)] = argb[i + k];
                    }

                    i += len;
                    continue;
                }

                uint pixel = argb[i];
                if (!cache.IsEmpty)
                {
                    int key = Vp8LBackwardRefs.HashPix(pixel, cacheShift);
                    if (cache[key] == pixel)
                    {
                        refs.Add(PixOrCopy.CacheIndex(key));
                        i++;
                        continue;
                    }

                    cache[key] = pixel;
                }

                refs.Add(PixOrCopy.Literal(pixel));
                i++;
            }
        }
        finally
        {
            if (cacheArray is not null)
                ArrayPool<uint>.Shared.Return(cacheArray);
        }
    }

    /// <summary>An interval of pixels [Start, End) over which a copy from <see cref="Index"/> costs <see cref="Cost"/>.</summary>
    private struct CostInterval
    {
        public long Cost;
        public int Start;
        public int End;
        public int Index;
        public int Previous;
        public int Next;
    }

    /// <summary>A run of copy lengths [Start, End) with the same length cost.</summary>
    private struct CostCacheInterval
    {
        public long Cost;
        public int Start;
        public int End;
    }

    /// <summary>
    /// Tracks, for every pixel, the cheapest way found so far to reach it, with the copies still
    /// in reach held as a sorted list of non-overlapping intervals of constant cost.
    /// </summary>
    private sealed class CostManager : IDisposable
    {
        private const int None = -1;

        private readonly ushort[] _dist;
        private long[]? _costs;
        private readonly int _pixelCount;
        private readonly long[] _costCache = ArrayPool<long>.Shared.Rent(MaxLength);
        private readonly CostCacheInterval[] _cacheIntervals;
        private readonly int _cacheIntervalCount;
        private readonly CostInterval[] _intervals = ArrayPool<CostInterval>.Shared.Rent(CostCacheIntervalSizeMax);
        private int _head = None;
        private int _free;
        private int _count;

        public CostManager(ushort[] dist, int pixelCount, CostModel model)
        {
            _dist = dist;
            _pixelCount = pixelCount;

            // The length costs, and the runs of lengths that cost the same: with this cost model
            // there are usually fewer than 20.
            int cacheSize = Math.Min(pixelCount, MaxLength);
            for (int i = 0; i < cacheSize; i++)
                _costCache[i] = model.LengthCost(i);
            int runs = 1;
            for (int i = 1; i < cacheSize; i++)
            {
                if (_costCache[i] != _costCache[i - 1])
                    runs++;
            }

            _cacheIntervals = ArrayPool<CostCacheInterval>.Shared.Rent(runs);
            _cacheIntervalCount = runs;
            int cur = 0;
            _cacheIntervals[0] = new CostCacheInterval { Start = 0, End = 1, Cost = _costCache[0] };
            for (int i = 1; i < cacheSize; i++)
            {
                if (_costCache[i] != _cacheIntervals[cur].Cost)
                    _cacheIntervals[++cur] = new CostCacheInterval { Start = i, Cost = _costCache[i] };
                _cacheIntervals[cur].End = i + 1;
            }

            for (int i = 0; i < CostCacheIntervalSizeMax; i++)
                _intervals[i].Next = i + 1 < CostCacheIntervalSizeMax ? i + 1 : None;
            _free = 0;

            _costs = ArrayPool<long>.Shared.Rent(pixelCount);
            Costs.Fill(long.MaxValue);
        }

        /// <summary>The cheapest cost found so far to reach each pixel.</summary>
        public Span<long> Costs => _costs.AsSpan(0, _pixelCount);

        public void Dispose()
        {
            if (_costs is null)
                return;
            ArrayPool<long>.Shared.Return(_costs);
            ArrayPool<long>.Shared.Return(_costCache);
            ArrayPool<CostCacheInterval>.Shared.Return(_cacheIntervals);
            ArrayPool<CostInterval>.Shared.Return(_intervals);
            _costs = null;
        }

        private void UpdateCost(int i, int position, long cost)
        {
            if (_costs![i] > cost)
            {
                _costs[i] = cost;
                _dist[i] = (ushort)(i - position + 1);
            }
        }

        private void UpdateCostPerInterval(int start, int end, int position, long cost)
        {
            for (int i = start; i < end; i++)
                UpdateCost(i, position, cost);
        }

        private void Connect(int previous, int next)
        {
            if (previous != None)
                _intervals[previous].Next = next;
            else
                _head = next;
            if (next != None)
                _intervals[next].Previous = previous;
        }

        private void Pop(int interval)
        {
            if (interval == None)
                return;
            Connect(_intervals[interval].Previous, _intervals[interval].Next);
            _intervals[interval].Next = _free;
            _free = interval;
            _count--;
        }

        /// <summary>Updates the cost of pixel <paramref name="i"/> from every interval over it, dropping those that end before it when <paramref name="clean"/>.</summary>
        public void UpdateCostAtIndex(int i, bool clean)
        {
            int current = _head;
            while (current != None && _intervals[current].Start <= i)
            {
                int next = _intervals[current].Next;
                if (_intervals[current].End <= i)
                {
                    if (clean)
                        Pop(current);
                }
                else
                {
                    UpdateCost(i, _intervals[current].Index, _intervals[current].Cost);
                }

                current = next;
            }
        }

        /// <summary>Links an interval into the list, sorted by start, searching from <paramref name="previous"/>.</summary>
        private void PositionOrphan(int current, int previous)
        {
            if (previous == None)
                previous = _head;
            while (previous != None && _intervals[current].Start < _intervals[previous].Start)
                previous = _intervals[previous].Previous;
            while (previous != None && _intervals[previous].Next != None && _intervals[_intervals[previous].Next].Start < _intervals[current].Start)
                previous = _intervals[previous].Next;

            Connect(current, previous != None ? _intervals[previous].Next : _head);
            Connect(previous, current);
        }

        private void Insert(int hint, long cost, int position, int start, int end)
        {
            if (start >= end)
                return;
            if (_count >= CostCacheIntervalSizeMax)
            {
                // Too many intervals: apply this one to its pixels now.
                UpdateCostPerInterval(start, end, position, cost);
                return;
            }

            int slot = _free;
            _free = _intervals[slot].Next;
            _intervals[slot] = new CostInterval { Cost = cost, Index = position, Start = start, End = end, Previous = None, Next = None };
            PositionOrphan(slot, hint);
            _count++;
        }

        /// <summary>
        /// Adds the copies from <paramref name="position"/> of every length up to
        /// <paramref name="len"/>, at <paramref name="distanceCost"/> plus each length's cost,
        /// splitting or dropping the intervals they beat.
        /// </summary>
        public void PushInterval(long distanceCost, int position, int len)
        {
            if (len < SkipDistance)
            {
                for (int j = position; j < position + len; j++)
                {
                    int k = j - position;
                    long cost = distanceCost + _costCache[k];
                    if (_costs![j] > cost)
                    {
                        _costs[j] = cost;
                        _dist[j] = (ushort)(k + 1);
                    }
                }

                return;
            }

            int interval = _head;
            for (int i = 0; i < _cacheIntervalCount && _cacheIntervals[i].Start < len; i++)
            {
                int start = position + _cacheIntervals[i].Start;
                int end = position + (_cacheIntervals[i].End > len ? len : _cacheIntervals[i].End);
                long cost = distanceCost + _cacheIntervals[i].Cost;

                int next;
                for (; interval != None && _intervals[interval].Start < end; interval = next)
                {
                    ref var current = ref _intervals[interval];
                    next = current.Next;
                    if (start >= current.End)
                        continue;

                    if (cost >= current.Cost)
                    {
                        // Worse than what is there: keep only the part before it.
                        int startNew = current.End;
                        Insert(interval, cost, position, start, current.Start);
                        start = startNew;
                        if (start >= end)
                            break;
                        continue;
                    }

                    if (start <= current.Start)
                    {
                        if (current.End <= end)
                        {
                            // Entirely covered by the new, cheaper interval.
                            Pop(interval);
                        }
                        else
                        {
                            current.Start = end;
                            break;
                        }
                    }
                    else if (end < current.End)
                    {
                        // The new interval sits inside the old one: split the old one around it.
                        int endOriginal = current.End;
                        current.End = start;
                        Insert(interval, current.Cost, current.Index, end, endOriginal);
                        interval = _intervals[interval].Next;
                        break;
                    }
                    else
                    {
                        current.End = start;
                    }
                }

                Insert(interval, cost, position, start, end);
            }
        }
    }
}
