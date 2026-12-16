// Symbol histograms of backward references, their estimated coding cost, and the clustering of
// per-tile histograms into the few Huffman code groups of the entropy image. A port of libwebp's
// src/enc/histogram_enc.c (BSD-3-Clause, see THIRD-PARTY-NOTICES.txt), at the non low effort
// settings. Costs are integers (bits scaled by 2^23); the only floating point is the bin index
// of HistogramAnalyzeEntropyBin, one multiply and one divide, as in libwebp.

using System.Buffers;
using System.Runtime.CompilerServices;

namespace TFM.Imaging.WebP.Lossless;

[InlineArray(5)]
internal struct FiveCosts
{
    private ulong _element;
}

[InlineArray(5)]
internal struct FiveSymbols
{
    private ushort _element;
}

[InlineArray(5)]
internal struct FiveFlags
{
    private bool _element;
}

/// <summary>
/// The symbol counts of one Huffman code group: green, length prefixes and cache indices in
/// <see cref="Literal"/>, then red, blue, alpha and distance prefixes. The counts live in a block
/// of a shared pooled array, so a set of thousands of histograms is one rental.
/// </summary>
internal sealed class Vp8LHistogram
{
    public const int LiteralIndex = 0, RedIndex = 1, BlueIndex = 2, AlphaIndex = 3, DistanceIndex = 4;

    // Where each population starts in a histogram's block, for code that counts into blocks directly.
    public const int RedOffset = 0;
    public const int BlueOffset = 256;
    public const int AlphaOffset = 512;
    public const int DistanceOffset = 768;
    public const int LiteralOffset = DistanceOffset + Vp8LEntropy.DistanceCodes;

    private uint[] _data = [];
    private int _offset;
    private int _capacityBits;

    /// <summary>A histogram with no counts yet: <see cref="Bind"/> gives it its block.</summary>
    public Vp8LHistogram()
    {
    }

    public Vp8LHistogram(uint[] data, int offset, int cacheBits) => Bind(data, offset, cacheBits);

    /// <summary>
    /// Points the histogram at its block of counts and resets every statistic, leaving it as a
    /// new one would be. A set keeps its histogram objects from one encode to the next and binds
    /// them again, so that an encode does not allocate thousands of them.
    /// </summary>
    public void Bind(uint[] data, int offset, int cacheBits)
    {
        _data = data;
        _offset = offset;
        _capacityBits = cacheBits;
        PaletteCodeBits = cacheBits;
        BitCost = 0;
        Costs = default;
        TrivialSymbol = default;
        IsUsed = default;
        BinId = 0;
    }

    /// <summary>The uints one histogram with <paramref name="cacheBits"/> of colour cache needs.</summary>
    public static int BlockSize(int cacheBits) => LiteralOffset + Vp8LEntropy.NumCodes(cacheBits);

    /// <summary>The colour cache bits the literal alphabet is sized for; at most the capacity it was made with.</summary>
    public int PaletteCodeBits;

    public ulong BitCost;
    public FiveCosts Costs;
    public FiveSymbols TrivialSymbol;
    public FiveFlags IsUsed;
    public int BinId;

    public Span<uint> Literal => _data.AsSpan(_offset + LiteralOffset, Vp8LEntropy.NumCodes(PaletteCodeBits));
    public Span<uint> Red => _data.AsSpan(_offset + RedOffset, 256);
    public Span<uint> Blue => _data.AsSpan(_offset + BlueOffset, 256);
    public Span<uint> Alpha => _data.AsSpan(_offset + AlphaOffset, 256);
    public Span<uint> Distance => _data.AsSpan(_offset + DistanceOffset, Vp8LEntropy.DistanceCodes);

    /// <summary>The population of one of the five codes, by <see cref="LiteralIndex"/> and the like.</summary>
    public Span<uint> Population(int index) => index switch
    {
        LiteralIndex => Literal,
        RedIndex => Red,
        BlueIndex => Blue,
        AlphaIndex => Alpha,
        _ => Distance
    };

    private Span<uint> All => _data.AsSpan(_offset, LiteralOffset + Vp8LEntropy.NumCodes(PaletteCodeBits));

    /// <summary>Zeroes the counts and resets the statistics: libwebp's HistogramClear.</summary>
    public void Clear()
    {
        All.Clear();
        ClearStats();
    }

    /// <summary>libwebp's HistogramStatsClear: every code assumed used and non-trivial.</summary>
    public void ClearStats()
    {
        for (int i = 0; i < 5; i++)
        {
            TrivialSymbol[i] = Vp8LEntropy.NonTrivialSymbol;
            IsUsed[i] = true;
        }

        BitCost = 0;
        Costs = default;
    }

    /// <summary>Zeroes the counts and every statistic, as libwebp's memset of a histogram set does.</summary>
    public void ZeroAll(int cacheBits)
    {
        PaletteCodeBits = cacheBits;
        _data.AsSpan(_offset, BlockSize(_capacityBits)).Clear();
        BitCost = 0;
        Costs = default;
        TrivialSymbol = default;
        IsUsed = default;
        BinId = 0;
    }

    public void CopyFrom(Vp8LHistogram source)
    {
        source.All.CopyTo(All);
        BitCost = source.BitCost;
        Costs = source.Costs;
        TrivialSymbol = source.TrivialSymbol;
        IsUsed = source.IsUsed;
        BinId = source.BinId;
    }

    /// <summary>Counts one literal, cache index or copy; copies count their distance prefix after mapping to a distance code for an image <paramref name="planeCodeWidth"/> wide, when that is above 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(in PixOrCopy v, int planeCodeWidth)
    {
        if (v.IsLiteral)
        {
            _data[_offset + AlphaOffset + (int)(v.Value >> 24)]++;
            _data[_offset + RedOffset + (int)((v.Value >> 16) & 0xFF)]++;
            _data[_offset + LiteralOffset + (int)((v.Value >> 8) & 0xFF)]++;
            _data[_offset + BlueOffset + (int)(v.Value & 0xFF)]++;
        }
        else if (v.IsCacheIndex)
        {
            _data[_offset + LiteralOffset + Vp8LEntropy.LiteralCodes + Vp8LEntropy.LengthCodes + (int)v.Value]++;
        }
        else
        {
            Vp8LEntropy.PrefixEncodeBits(v.Length, out int code, out _);
            _data[_offset + LiteralOffset + Vp8LEntropy.LiteralCodes + code]++;
            int distance = planeCodeWidth > 0 ? Vp8LBackwardRefs.DistanceToPlaneCode(planeCodeWidth, (int)v.Value) : (int)v.Value;
            Vp8LEntropy.PrefixEncodeBits(distance, out code, out _);
            _data[_offset + DistanceOffset + code]++;
        }
    }

    /// <summary>Adds every reference: libwebp's VP8LHistogramStoreRefs.</summary>
    public void AddAll(Vp8LBackwardRefs refs, int planeCodeWidth = 0)
    {
        foreach (ref readonly var v in refs.Span)
            Add(v, planeCodeWidth);
    }

    /// <summary>Clears and counts <paramref name="refs"/> with a literal alphabet for <paramref name="cacheBits"/>: libwebp's VP8LHistogramCreate.</summary>
    public void Create(Vp8LBackwardRefs refs, int cacheBits)
    {
        PaletteCodeBits = cacheBits;
        Clear();
        AddAll(refs);
    }

    /// <summary>Entropy plus Huffman header plus extra bits: libwebp's VP8LHistogramEstimateBits.</summary>
    public ulong EstimateBits()
    {
        ulong cost = 0;
        for (int i = 0; i < 5; i++)
            cost += PopulationCost(Population(i), out _, out _);
        cost += (ulong)(Vp8LEntropy.ExtraCost(Literal.Slice(Vp8LEntropy.LiteralCodes, Vp8LEntropy.LengthCodes)) +
            Vp8LEntropy.ExtraCost(Distance)) << Vp8LEntropy.PrecisionBits;
        return cost;
    }

    /// <summary>The cost of one population, whether it has a single symbol, and whether it has any.</summary>
    public static ulong PopulationCost(ReadOnlySpan<uint> population, out ushort trivialSymbol, out bool isUsed)
    {
        Vp8LEntropy.EntropyUnrefined(population, out var entropy, out var streaks);
        trivialSymbol = entropy.Nonzeros == 1 ? (ushort)entropy.NonzeroCode : Vp8LEntropy.NonTrivialSymbol;
        isUsed = streaks.NonZero0 != 0 || streaks.NonZero1 != 0;
        return Vp8LEntropy.Refine(entropy) + Vp8LEntropy.FinalHuffmanCost(streaks);
    }

    /// <summary>Works out every code's cost and the total: libwebp's ComputeHistogramCost.</summary>
    public void ComputeCost()
    {
        ulong total = 0;
        for (int i = 0; i < 5; i++)
        {
            Costs[i] = PopulationCost(Population(i), out ushort trivial, out bool used);
            TrivialSymbol[i] = trivial;
            IsUsed[i] = used;
            total += Costs[i];
        }

        BitCost = total;
    }
}

/// <summary>
/// A fixed number of histograms over one pooled array. <see cref="Histograms"/> is reordered and
/// shrunk by clustering; <see cref="Clear"/> restores every histogram, as libwebp's
/// VP8LHistogramSetClear resets its pointers.
/// </summary>
/// <remarks>
/// The histogram objects are pooled with the array that holds them: that array goes back to
/// <see cref="ArrayPool{T}.Shared"/> with its objects still in it, and the next set to rent it
/// binds them to its own counts, making only the ones that are missing. <see cref="Histograms"/>
/// is emptied before it goes back, since clustering leaves it holding some objects twice and one
/// that belongs to the caller, so no object is ever in two pooled arrays.
/// </remarks>
internal sealed class Vp8LHistogramSet : IDisposable
{
    private uint[]? _data;
    private Vp8LHistogram[] _all;
    private readonly int _cacheBits;

    public Vp8LHistogramSet(int size, int cacheBits)
    {
        _cacheBits = cacheBits;
        int block = Vp8LHistogram.BlockSize(cacheBits);
        _data = ArrayPool<uint>.Shared.Rent(block * size);
        _all = ArrayPool<Vp8LHistogram>.Shared.Rent(size);
        Histograms = ArrayPool<Vp8LHistogram>.Shared.Rent(size);
        for (int i = 0; i < size; i++)
        {
            var histogram = _all[i] ??= new Vp8LHistogram();
            histogram.Bind(_data, i * block, cacheBits);
            histogram.ClearStats();
            Histograms[i] = histogram;
        }

        MaxSize = size;
        Size = size;
    }

    /// <summary>The histograms in use, in the first <see cref="Size"/> places; the array may be longer than <see cref="MaxSize"/>.</summary>
    public Vp8LHistogram[] Histograms { get; private set; }
    public int Size { get; set; }
    public int MaxSize { get; }

    public void Clear()
    {
        for (int i = 0; i < MaxSize; i++)
        {
            Histograms[i] = _all[i];
            _all[i].ZeroAll(_cacheBits);
        }

        Size = MaxSize;
    }

    /// <summary>Removes histogram <paramref name="i"/> by moving the last one into its place.</summary>
    public void Remove(int i)
    {
        Histograms[i] = Histograms[Size - 1];
        Size--;
    }

    public void Dispose()
    {
        if (_data is null)
            return;
        ArrayPool<uint>.Shared.Return(_data);
        _data = null;

        // The histograms must not be used past here: their counts have gone back to the pool.
        Histograms.AsSpan(0, MaxSize).Clear();
        ArrayPool<Vp8LHistogram>.Shared.Return(Histograms);
        ArrayPool<Vp8LHistogram>.Shared.Return(_all);
        Histograms = [];
        _all = [];
    }
}

/// <summary>A histogram with its own pooled block, for scratch use.</summary>
internal sealed class Vp8LOwnedHistogram : IDisposable
{
    private uint[]? _data;

    public Vp8LOwnedHistogram(int cacheBits)
    {
        _data = ArrayPool<uint>.Shared.Rent(Vp8LHistogram.BlockSize(cacheBits));
        Histogram = new Vp8LHistogram(_data, 0, cacheBits);
        Histogram.Clear();
    }

    public Vp8LHistogram Histogram { get; }

    public void Dispose()
    {
        if (_data is not null)
            ArrayPool<uint>.Shared.Return(_data);
        _data = null;
    }
}
