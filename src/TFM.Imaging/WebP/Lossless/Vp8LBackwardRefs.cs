// LZ77 for the lossless encoder: a hash chain of best matches per pixel, the standard, run
// length and box searches over it, the colour cache size choice, and the cache applied to the
// references. A port of libwebp's src/enc/backward_references_enc.c and the colour cache of
// src/utils/color_cache_utils.h (BSD-3-Clause, see THIRD-PARTY-NOTICES.txt), with the low effort
// path of method 0 and without the separate no-cache candidate (which only methods 5 and 6 try).

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace TFM.Imaging.WebP.Lossless;

/// <summary>One symbol of the LZ77 stream: a literal pixel, a colour cache index, or a copy.</summary>
internal struct PixOrCopy
{
    public const byte LiteralMode = 0, CacheMode = 1, CopyMode = 2;

    /// <summary>The ARGB pixel, the cache index, or the distance (in pixels, or as a plane code once mapped).</summary>
    public uint Value;
    public ushort Length;
    public byte Mode;

    public readonly bool IsLiteral => Mode == LiteralMode;
    public readonly bool IsCacheIndex => Mode == CacheMode;
    public readonly bool IsCopy => Mode == CopyMode;

    public static PixOrCopy Literal(uint argb) => new() { Value = argb, Length = 1, Mode = LiteralMode };
    public static PixOrCopy CacheIndex(int index) => new() { Value = (uint)index, Length = 1, Mode = CacheMode };
    public static PixOrCopy Copy(int distance, int length) => new() { Value = (uint)distance, Length = (ushort)length, Mode = CopyMode };
}

/// <summary>A growable pooled list of <see cref="PixOrCopy"/>.</summary>
internal sealed class Vp8LBackwardRefs : IDisposable
{
    private PixOrCopy[] _items;

    public Vp8LBackwardRefs(int capacity) => _items = ArrayPool<PixOrCopy>.Shared.Rent(Math.Max(capacity, 256));

    public int Count { get; private set; }

    public Span<PixOrCopy> Span => _items.AsSpan(0, Count);

    public void Clear() => Count = 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(PixOrCopy v)
    {
        if (Count == _items.Length)
            Grow();
        _items[Count++] = v;
    }

    private void Grow()
    {
        var grown = ArrayPool<PixOrCopy>.Shared.Rent(_items.Length * 2);
        _items.AsSpan(0, Count).CopyTo(grown);
        ArrayPool<PixOrCopy>.Shared.Return(_items);
        _items = grown;
    }

    public void Swap(Vp8LBackwardRefs other)
    {
        (_items, other._items) = (other._items, _items);
        (Count, other.Count) = (other.Count, Count);
    }

    public void CopyFrom(Vp8LBackwardRefs other)
    {
        Count = 0;
        while (_items.Length < other.Count)
            Grow();
        other.Span.CopyTo(_items);
        Count = other.Count;
    }

    public void Dispose()
    {
        if (_items.Length > 0)
            ArrayPool<PixOrCopy>.Shared.Return(_items);
        _items = [];
        Count = 0;
    }

    // ---------------------------------------------------------------------------------------

    public const int MaxLength = (1 << MaxLengthBits) - 1;
    public const int MaxLengthBits = 12;
    public const int MaxColourCacheBits = 10;

    private const int HashBits = 18;
    private const int HashSize = 1 << HashBits;
    private const int WindowSizeBits = 20;
    private const int WindowSize = (1 << WindowSizeBits) - 120;
    private const int MinLength = 4;
    private const int WindowOffsetsSizeMax = 32;

    [Flags]
    public enum Lz77
    {
        Standard = 1,
        Rle = 2,
        Box = 4
    }

    /// <summary>The inverse of the decoder's distance map: from yi * 16 + 8 - xi to the plane code less 1, 255 where none.</summary>
    private static readonly byte[] PlaneToCode = BuildPlaneToCode();

    private static byte[] BuildPlaneToCode()
    {
        var lut = new byte[128];
        lut.AsSpan().Fill(255);
        var map = Vp8LDecoder.DistanceMap;
        for (int code = 0; code < map.Length; code++)
            lut[map[code]] = (byte)code;
        return lut;
    }

    /// <summary>Maps a distance in pixels to its distance code: 1 to 120 for the 2D neighbourhood, distance + 120 otherwise.</summary>
    public static int DistanceToPlaneCode(int xsize, int distance)
    {
        int yOffset = distance / xsize;
        int xOffset = distance - yOffset * xsize;
        if (xOffset <= 8 && yOffset < 8)
            return PlaneToCode[yOffset * 16 + 8 - xOffset] + 1;
        if (xOffset > xsize - 8 && yOffset < 7)
            return PlaneToCode[(yOffset + 1) * 16 + 8 + (xsize - xOffset)] + 1;
        return distance + 120;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MatchLength(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b, int limit) => a[..limit].CommonPrefixLength(b[..limit]);

    /// <summary>
    /// 0 when the two runs differ at <paramref name="bestLength"/> (so cannot beat it), otherwise
    /// how far they match up to <paramref name="limit"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindMatchLength(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b, int bestLength, int limit) =>
        a[bestLength] != b[bestLength] ? 0 : MatchLength(a, b, limit);

    // ---------------------------------------------------------------------------------------
    // Hash chain

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint PairHash(uint first, uint second) => (second * 0xC6A4A793u + first * 0x5BD1E996u) >> (32 - HashBits);

    /// <summary>
    /// Finds, for every pixel, the longest earlier match within the window the quality allows,
    /// stored as distance &lt;&lt; 12 | length in <paramref name="chain"/>. With
    /// <paramref name="lowEffort"/> the pixel above and the one to the left are not tried first,
    /// so only the chain is searched.
    /// </summary>
    public static void HashChainFill(Span<uint> chain, int quality, ReadOnlySpan<uint> argb, int xsize, int ysize, bool lowEffort)
    {
        int size = xsize * ysize;
        int iterMax = 8 + quality * quality / 128;
        int windowSize = quality > 75 ? WindowSize : quality > 50 ? xsize << 8 : quality > 25 ? xsize << 6 : xsize << 4;
        if (windowSize > WindowSize)
            windowSize = WindowSize;

        if (size <= 2)
        {
            chain[0] = chain[size - 1] = 0;
            return;
        }

        // The chain of earlier positions with the same hash lives in the output until each
        // position's match overwrites it; positions are processed from the end, and a chain
        // only ever points backwards.
        var links = MemoryMarshal.Cast<uint, int>(chain);
        int[] firstIndex = ArrayPool<int>.Shared.Rent(HashSize);
        try
        {
            firstIndex.AsSpan(0, HashSize).Fill(-1);
            bool same = argb[0] == argb[1];
            int pos;
            for (pos = 0; pos < size - 2;)
            {
                bool sameNext = argb[pos + 1] == argb[pos + 2];
                if (same && sameNext)
                {
                    // A run of one colour: hash the colour with the run length left instead,
                    // since every pair in the run would hash alike.
                    uint colour = argb[pos];
                    int len = 1;
                    while (pos + len + 2 < size && argb[pos + len + 2] == colour)
                        len++;
                    if (len > MaxLength)
                    {
                        // Matches at distance 1 are found directly below; leave these unlinked.
                        links.Slice(pos, len - MaxLength).Fill(-1);
                        pos += len - MaxLength;
                        len = MaxLength;
                    }

                    while (len > 0)
                    {
                        uint hash = PairHash(colour, (uint)len--);
                        links[pos] = firstIndex[hash];
                        firstIndex[hash] = pos++;
                    }

                    same = false;
                }
                else
                {
                    uint hash = PairHash(argb[pos], argb[pos + 1]);
                    links[pos] = firstIndex[hash];
                    firstIndex[hash] = pos++;
                    same = sameNext;
                }
            }

            links[pos] = firstIndex[PairHash(argb[pos], argb[pos + 1])];
        }
        finally
        {
            ArrayPool<int>.Shared.Return(firstIndex);
        }

        chain[0] = chain[size - 1] = 0;
        for (int basePosition = size - 2; basePosition > 0;)
        {
            int maxLen = Math.Min(size - 1 - basePosition, MaxLength);
            var start = argb[basePosition..];
            int iter = iterMax;
            int bestLength = 0;
            int bestDistance = 0;
            int minPos = basePosition > windowSize ? basePosition - windowSize : 0;
            int lengthMax = maxLen < 256 ? maxLen : 256;

            int pos = links[basePosition];

            if (!lowEffort)
            {
                // Try the pixel above and the one to the left first.
                if (basePosition >= xsize)
                {
                    int length = FindMatchLength(argb[(basePosition - xsize)..], start, bestLength, maxLen);
                    if (length > bestLength)
                    {
                        bestLength = length;
                        bestDistance = xsize;
                    }

                    iter--;
                }

                {
                    int length = FindMatchLength(argb[(basePosition - 1)..], start, bestLength, maxLen);
                    if (length > bestLength)
                    {
                        bestLength = length;
                        bestDistance = 1;
                    }

                    iter--;
                }

                if (bestLength == MaxLength)
                    pos = minPos - 1;
            }

            uint bestArgb = start[bestLength];
            for (; pos >= minPos && --iter != 0; pos = links[pos])
            {
                if (argb[pos + bestLength] != bestArgb)
                    continue;
                int length = MatchLength(argb[pos..], start, maxLen);
                if (bestLength < length)
                {
                    bestLength = length;
                    bestDistance = basePosition - pos;
                    bestArgb = start[bestLength];
                    if (bestLength >= lengthMax)
                        break;
                }
            }

            // The same match also serves the pixels to the left while they keep matching.
            int maxBasePosition = basePosition;
            while (true)
            {
                chain[basePosition] = ((uint)bestDistance << MaxLengthBits) | (uint)bestLength;
                basePosition--;
                if (bestDistance == 0 || basePosition == 0)
                    break;
                if (basePosition < bestDistance || argb[basePosition - bestDistance] != argb[basePosition])
                    break;

                // At the maximum length a closer match of the same length may exist, unless the
                // match is already the closest possible.
                if (bestLength == MaxLength && bestDistance != 1 && basePosition + MaxLength < maxBasePosition)
                    break;
                if (bestLength < MaxLength)
                {
                    bestLength++;
                    maxBasePosition = basePosition;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ChainOffset(ReadOnlySpan<uint> chain, int i) => (int)(chain[i] >> MaxLengthBits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ChainLength(ReadOnlySpan<uint> chain, int i) => (int)(chain[i] & ((1u << MaxLengthBits) - 1));

    // ---------------------------------------------------------------------------------------
    // Colour cache

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int HashPix(uint argb, int shift) => (int)((argb * 0x1E35A7BDu) >> shift);

    // ---------------------------------------------------------------------------------------
    // Reference searches

    private static void AddLiteral(uint pixel, Span<uint> cache, int cacheShift, Vp8LBackwardRefs refs)
    {
        if (!cache.IsEmpty)
        {
            int key = HashPix(pixel, cacheShift);
            if (cache[key] == pixel)
            {
                refs.Add(PixOrCopy.CacheIndex(key));
                return;
            }

            cache[key] = pixel;
        }

        refs.Add(PixOrCopy.Literal(pixel));
    }

    /// <summary>Copies only at distance 1 (a run) or one row up, else literals.</summary>
    private static void Rle(int xsize, int ysize, ReadOnlySpan<uint> argb, Vp8LBackwardRefs refs)
    {
        int count = xsize * ysize;
        refs.Clear();
        refs.Add(PixOrCopy.Literal(argb[0]));
        int i = 1;
        while (i < count)
        {
            int maxLen = Math.Min(count - i, MaxLength);
            int rleLength = FindMatchLength(argb[i..], argb[(i - 1)..], 0, maxLen);
            int rowLength = i < xsize ? 0 : FindMatchLength(argb[i..], argb[(i - xsize)..], 0, maxLen);
            if (rleLength >= rowLength && rleLength >= MinLength)
            {
                refs.Add(PixOrCopy.Copy(1, rleLength));
                i += rleLength;
            }
            else if (rowLength >= MinLength)
            {
                refs.Add(PixOrCopy.Copy(xsize, rowLength));
                i += rowLength;
            }
            else
            {
                refs.Add(PixOrCopy.Literal(argb[i]));
                i++;
            }
        }
    }

    /// <summary>
    /// Greedy LZ77 over the hash chain, except that a match is cut short when that lets the
    /// next match reach further.
    /// </summary>
    private static void Lz77Standard(int xsize, int ysize, ReadOnlySpan<uint> argb, ReadOnlySpan<uint> chain, Vp8LBackwardRefs refs)
    {
        int count = xsize * ysize;
        int lastCheck = -1;
        refs.Clear();
        for (int i = 0; i < count;)
        {
            int offset = ChainOffset(chain, i);
            int len = ChainLength(chain, i);
            if (len >= MinLength)
            {
                int lenInitial = len;
                int maxReach = 0;
                int jMax = i + lenInitial >= count ? count - 1 : i + lenInitial;
                lastCheck = i > lastCheck ? i : lastCheck;
                for (int j = lastCheck + 1; j <= jMax; j++)
                {
                    int lenJ = ChainLength(chain, j);
                    int reach = j + (lenJ >= MinLength ? lenJ : 1);
                    if (reach > maxReach)
                    {
                        len = j - i;
                        maxReach = reach;
                        if (maxReach >= count)
                            break;
                    }
                }
            }
            else
            {
                len = 1;
            }

            if (len == 1)
                refs.Add(PixOrCopy.Literal(argb[i]));
            else
                refs.Add(PixOrCopy.Copy(offset, len));
            i += len;
        }
    }

    /// <summary>
    /// LZ77 restricted to the 32 nearest 2D offsets, whose distance codes are cheapest, built
    /// into its own chain and then run through <see cref="Lz77Standard"/>.
    /// </summary>
    private static void Lz77Box(int xsize, int ysize, ReadOnlySpan<uint> argb, ReadOnlySpan<uint> bestChain, Span<uint> chain, Vp8LBackwardRefs refs)
    {
        int count = xsize * ysize;
        ushort[] countsArray = ArrayPool<ushort>.Shared.Rent(count);
        try
        {
            // counts[i]: how many times the pixel at i repeats from there, up to MaxLength.
            var counts = countsArray.AsSpan(0, count);
            counts[count - 1] = 1;
            for (int i = count - 2; i >= 0; i--)
                counts[i] = argb[i] == argb[i + 1] ? (ushort)(counts[i + 1] + (counts[i + 1] != MaxLength ? 1 : 0)) : (ushort)1;

            Span<int> windowOffsets = stackalloc int[WindowOffsetsSizeMax];
            Span<int> windowOffsetsNew = stackalloc int[WindowOffsetsSizeMax];
            windowOffsets.Clear();
            windowOffsetsNew.Clear();
            int windowOffsetsSize = 0, windowOffsetsNewSize = 0;
            for (int y = 0; y <= 6; y++)
            {
                for (int x = -6; x <= 6; x++)
                {
                    int offset = y * xsize + x;
                    if (offset <= 0)
                        continue;
                    int planeCode = DistanceToPlaneCode(xsize, offset) - 1;
                    if (planeCode >= WindowOffsetsSizeMax)
                        continue;
                    windowOffsets[planeCode] = offset;
                }
            }

            // Narrow images do not reach every code.
            for (int i = 0; i < WindowOffsetsSizeMax; i++)
            {
                if (windowOffsets[i] != 0)
                    windowOffsets[windowOffsetsSize++] = windowOffsets[i];
            }

            // The offsets that reach pixels the previous pixel's offsets could not.
            for (int i = 0; i < windowOffsetsSize; i++)
            {
                bool reachable = false;
                for (int j = 0; j < windowOffsetsSize && !reachable; j++)
                    reachable |= windowOffsets[i] == windowOffsets[j] + 1;
                if (!reachable)
                    windowOffsetsNew[windowOffsetsNewSize++] = windowOffsets[i];
            }

            int bestOffsetPrevious = -1, bestLengthPrevious = -1;
            chain[0] = 0;
            for (int i = 1; i < count; i++)
            {
                int bestLength = ChainLength(bestChain, i);
                int bestOffset = 0;
                bool compute = true;
                if (bestLength >= MaxLength)
                {
                    bestOffset = ChainOffset(bestChain, i);
                    for (int k = 0; k < windowOffsetsSize; k++)
                    {
                        if (bestOffset == windowOffsets[k])
                        {
                            compute = false;
                            break;
                        }
                    }
                }

                if (compute)
                {
                    bool usePrevious = bestLengthPrevious > 1 && bestLengthPrevious < MaxLength;
                    int numOffsets = usePrevious ? windowOffsetsNewSize : windowOffsetsSize;
                    bestLength = usePrevious ? bestLengthPrevious - 1 : 0;
                    bestOffset = usePrevious ? bestOffsetPrevious : 0;
                    for (int k = 0; k < numOffsets; k++)
                    {
                        int candidate = usePrevious ? windowOffsetsNew[k] : windowOffsets[k];
                        int jOffset = i - candidate;
                        if (jOffset < 0 || argb[jOffset] != argb[i])
                            continue;

                        // The match is the sum of how far each colour repeats at both places.
                        int length = 0;
                        int j = i;
                        do
                        {
                            int countOffset = counts[jOffset];
                            int countJ = counts[j];
                            if (countOffset != countJ)
                            {
                                length += Math.Min(countOffset, countJ);
                                break;
                            }

                            length += countOffset;
                            jOffset += countOffset;
                            j += countOffset;
                        }
                        while (length <= MaxLength && j < count && argb[jOffset] == argb[j]);

                        if (bestLength < length)
                        {
                            bestOffset = candidate;
                            if (length >= MaxLength)
                            {
                                bestLength = MaxLength;
                                break;
                            }

                            bestLength = length;
                        }
                    }
                }

                if (bestLength <= MinLength)
                {
                    chain[i] = 0;
                    bestOffsetPrevious = 0;
                    bestLengthPrevious = 0;
                }
                else
                {
                    chain[i] = ((uint)bestOffset << MaxLengthBits) | (uint)bestLength;
                    bestOffsetPrevious = bestOffset;
                    bestLengthPrevious = bestLength;
                }
            }

            chain[0] = 0;
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(countsArray);
        }

        Lz77Standard(xsize, ysize, argb, chain, refs);
    }

    /// <summary>Turns copy distances into distance codes.</summary>
    private static void To2DLocality(int xsize, Vp8LBackwardRefs refs)
    {
        foreach (ref var v in refs.Span)
        {
            if (v.IsCopy)
                v.Value = (uint)DistanceToPlaneCode(xsize, (int)v.Value);
        }
    }

    /// <summary>
    /// The colour cache size, 0 to <paramref name="maxBits"/>, whose histogram estimates the
    /// fewest bits for <paramref name="refs"/>; no cache at quality 25 and below.
    /// </summary>
    private static int BestCacheSize(ReadOnlySpan<uint> argb, int quality, Vp8LBackwardRefs refs, int maxBits)
    {
        if (quality <= 25 || maxBits == 0)
            return 0;

        // One histogram per cache size, 0 to maxBits, in equal blocks of one array.
        int block = Vp8LHistogram.BlockSize(maxBits);
        uint[] histoArray = ArrayPool<uint>.Shared.Rent((maxBits + 1) * block);
        uint[] caches = ArrayPool<uint>.Shared.Rent(2 << maxBits);
        try
        {
            caches.AsSpan(0, 2 << maxBits).Clear();
            var histos = histoArray.AsSpan(0, (maxBits + 1) * block);
            histos.Clear();
            const int cacheCodes = Vp8LHistogram.LiteralOffset + Vp8LEntropy.LiteralCodes + Vp8LEntropy.LengthCodes;

            // The cache of i bits sits at offset 2^i, so all fit in 2^(max + 1).
            int pos = 0;
            foreach (ref readonly var v in refs.Span)
            {
                if (v.IsLiteral)
                {
                    uint pix = argb[pos++];
                    int a = (int)(pix >> 24), r = (int)((pix >> 16) & 0xFF), g = (int)((pix >> 8) & 0xFF), b = (int)(pix & 0xFF);
                    int key = HashPix(pix, 32 - maxBits);
                    histos[Vp8LHistogram.BlueOffset + b]++;
                    histos[Vp8LHistogram.LiteralOffset + g]++;
                    histos[Vp8LHistogram.RedOffset + r]++;
                    histos[Vp8LHistogram.AlphaOffset + a]++;

                    // A histogram with a cache counts the literal's four channels unless the
                    // cache holds it, which on most images it seldom does. So the channels are
                    // counted once, above, and each cache that holds the pixel takes them off
                    // again; the first histogram's counts are added to the others at the end.
                    for (int i = maxBits, at = maxBits * block; i >= 1; i--, key >>= 1, at -= block)
                    {
                        ref uint slot = ref caches[(1 << i) + key];
                        if (slot == pix)
                        {
                            histos[at + cacheCodes + key]++;
                            histos[at + Vp8LHistogram.BlueOffset + b]--;
                            histos[at + Vp8LHistogram.LiteralOffset + g]--;
                            histos[at + Vp8LHistogram.RedOffset + r]--;
                            histos[at + Vp8LHistogram.AlphaOffset + a]--;
                        }
                        else
                        {
                            slot = pix;
                        }
                    }
                }
                else
                {
                    // Distances and lengths cost the same whatever the cache size, except the
                    // length prefix that shares the green alphabet.
                    int len = v.Length;
                    Vp8LEntropy.PrefixEncodeBits(len, out int code, out _);
                    for (int i = 0; i <= maxBits; i++)
                        histos[i * block + Vp8LHistogram.LiteralOffset + Vp8LEntropy.LiteralCodes + code]++;

                    uint previous = argb[pos] ^ 0xFFFFFFFFu;
                    do
                    {
                        uint pix = argb[pos];
                        if (pix != previous)
                        {
                            int key = HashPix(pix, 32 - maxBits);
                            for (int i = maxBits; i >= 1; i--, key >>= 1)
                                caches[(1 << i) + key] = pix;
                            previous = pix;
                        }

                        pos++;
                    }
                    while (--len != 0);
                }
            }

            // The literals every histogram shares: red, blue and alpha, which start the block, and green.
            for (int i = 1; i <= maxBits; i++)
            {
                AddCounts(histos[..Vp8LHistogram.DistanceOffset], histos.Slice(i * block, Vp8LHistogram.DistanceOffset));
                AddCounts(histos.Slice(Vp8LHistogram.LiteralOffset, Vp8LEntropy.LiteralCodes),
                    histos.Slice(i * block + Vp8LHistogram.LiteralOffset, Vp8LEntropy.LiteralCodes));
            }

            int best = 0;
            ulong entropyMin = ulong.MaxValue;
            for (int i = 0; i <= maxBits; i++)
            {
                ulong entropy = new Vp8LHistogram(histoArray, i * block, i).EstimateBits();
                if (i == 0 || entropy < entropyMin)
                {
                    entropyMin = entropy;
                    best = i;
                }
            }

            return best;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(histoArray);
            ArrayPool<uint>.Shared.Return(caches);
        }
    }

    private static void AddCounts(ReadOnlySpan<uint> from, Span<uint> to)
    {
        for (int i = 0; i < to.Length; i++)
            to[i] += from[i];
    }

    /// <summary>Rewrites literals that the colour cache holds as cache indices.</summary>
    private static void ApplyLocalCache(ReadOnlySpan<uint> argb, int cacheBits, Vp8LBackwardRefs refs)
    {
        int size = 1 << cacheBits;
        int shift = 32 - cacheBits;
        uint[] cacheArray = ArrayPool<uint>.Shared.Rent(size);
        try
        {
            var cache = cacheArray.AsSpan(0, size);
            cache.Clear();
            int pixelIndex = 0;
            foreach (ref var v in refs.Span)
            {
                if (v.IsLiteral)
                {
                    uint literal = v.Value;
                    int key = HashPix(literal, shift);
                    if (cache[key] == literal)
                        v = PixOrCopy.CacheIndex(key);
                    else
                        cache[key] = literal;
                    pixelIndex++;
                }
                else
                {
                    for (int k = 0; k < v.Length; k++)
                        cache[HashPix(argb[pixelIndex + k], shift)] = argb[pixelIndex + k];
                    pixelIndex += v.Length;
                }
            }
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(cacheArray);
        }
    }

    /// <summary>
    /// Tries each LZ77 search in <paramref name="types"/>, each with its best colour cache, keeps
    /// the cheapest in <paramref name="best"/>, refines it by cost-model path finding at quality
    /// 25 and over, and maps its distances to distance codes. Returns the colour cache bits.
    /// With <paramref name="lowEffort"/> (libwebp's GetBackwardReferencesLowEffort) it is the
    /// standard search alone: no other candidate, no colour cache and no path finding.
    /// </summary>
    public static int GetBackwardReferences(int width, int height, ReadOnlySpan<uint> argb, int quality, bool lowEffort, Lz77 types,
        int cacheBitsMax, ReadOnlySpan<uint> hashChain, Vp8LBackwardRefs best, Vp8LBackwardRefs scratch)
    {
        if (lowEffort)
        {
            Lz77Standard(width, height, argb, hashChain, best);
            To2DLocality(width, best);
            return 0;
        }

        int count = width * height;
        Lz77 bestType = 0;
        ulong bestCost = ulong.MaxValue;
        int bestCacheBits = 0;
        uint[]? boxChain = null;
        using var histo = new Vp8LOwnedHistogram(MaxColourCacheBits);
        try
        {
            foreach (var type in (ReadOnlySpan<Lz77>)[Lz77.Standard, Lz77.Rle, Lz77.Box])
            {
                if ((types & type) == 0)
                    continue;
                switch (type)
                {
                    case Lz77.Rle:
                        Rle(width, height, argb, scratch);
                        break;
                    case Lz77.Standard:
                        // Without a cache: the ideal references with one are not that different.
                        Lz77Standard(width, height, argb, hashChain, scratch);
                        break;
                    default:
                        boxChain = ArrayPool<uint>.Shared.Rent(count);
                        Lz77Box(width, height, argb, hashChain, boxChain.AsSpan(0, count), scratch);
                        break;
                }

                int cacheBits = BestCacheSize(argb, quality, scratch, cacheBitsMax);
                if (cacheBits > 0)
                    ApplyLocalCache(argb, cacheBits, scratch);

                histo.Histogram.Create(scratch, cacheBits);
                ulong cost = histo.Histogram.EstimateBits();
                if (cost < bestCost)
                {
                    best.Swap(scratch);
                    bestCost = cost;
                    bestType = type;
                    bestCacheBits = cacheBits;
                }
            }

            // Path finding over a cost model improves on greedy LZ77, but is costly.
            if (bestType is Lz77.Standard or Lz77.Box && quality >= 25)
            {
                var chain = bestType == Lz77.Standard ? hashChain : boxChain.AsSpan(0, count);
                Vp8LBackwardRefsCost.TraceBackwards(width, height, argb, bestCacheBits, chain, best, scratch);
                histo.Histogram.Create(scratch, bestCacheBits);
                if (histo.Histogram.EstimateBits() < bestCost)
                    best.Swap(scratch);
            }

            To2DLocality(width, best);
            return bestCacheBits;
        }
        finally
        {
            if (boxChain is not null)
                ArrayPool<uint>.Shared.Return(boxChain);
        }
    }
}
