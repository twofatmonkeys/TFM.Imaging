// Builds length-limited Huffman codes from histograms and codes their lengths for the VP8L
// bitstream. A port of libwebp's src/utils/huffman_encode_utils.c (BSD-3-Clause, see
// THIRD-PARTY-NOTICES.txt).

namespace TFM.Imaging.WebP.Lossless;

/// <summary>One code length symbol with its extra bits, as written into a Huffman code header.</summary>
internal struct HuffmanToken
{
    public byte Code;
    public byte ExtraBits;
}

/// <summary>A node while building a tree: a leaf (<see cref="Value"/> the symbol) or a pair in the pool.</summary>
internal struct HuffmanTreeNode
{
    public uint TotalCount;
    public int Value;
    public int PoolIndexLeft;
    public int PoolIndexRight;
}

internal static class Vp8LHuffmanEncoder
{
    public const int MaxCodeLength = 15;

    /// <summary>
    /// Turns a histogram into code lengths of at most <paramref name="depthLimit"/> bits and the
    /// bit-reversed codes to write. The histogram is changed: counts are smoothed first so that
    /// the code lengths run-length code better, as libwebp does. <paramref name="tree"/> is
    /// scratch of at least three times the histogram length.
    /// </summary>
    public static void CreateTree(Span<uint> histogram, int depthLimit, Span<byte> goodForRle, Span<HuffmanTreeNode> tree,
        Span<byte> lengths, Span<ushort> codes)
    {
        int symbols = histogram.Length;
        goodForRle[..symbols].Clear();
        OptimizeForRle(symbols, goodForRle, histogram);
        lengths[..symbols].Clear();
        GenerateOptimalTree(histogram, tree, depthLimit, lengths[..symbols]);
        ConvertBitDepthsToSymbols(lengths[..symbols], codes[..symbols]);
    }

    private static bool CollapseToStrideAverage(int a, int b) => Math.Abs(a - b) < 4;

    /// <summary>Changes the counts so that the code lengths, and so their run-length coding, come out shorter.</summary>
    private static void OptimizeForRle(int length, Span<byte> goodForRle, Span<uint> counts)
    {
        for (; length >= 0; length--)
        {
            if (length == 0)
                return;
            if (counts[length - 1] != 0)
                break;
        }

        // Mark runs that already code well: zeros of 5 or more, other values of 7 or more.
        {
            uint symbol = counts[0];
            int stride = 0;
            for (int i = 0; i < length + 1; i++)
            {
                if (i == length || counts[i] != symbol)
                {
                    if ((symbol == 0 && stride >= 5) || (symbol != 0 && stride >= 7))
                    {
                        for (int k = 0; k < stride; k++)
                            goodForRle[i - k - 1] = 1;
                    }

                    stride = 1;
                    if (i != length)
                        symbol = counts[i];
                }
                else
                {
                    stride++;
                }
            }
        }

        // Replace runs of similar counts by their average where that makes more runs.
        {
            uint stride = 0;
            uint limit = counts[0];
            uint sum = 0;
            for (int i = 0; i < length + 1; i++)
            {
                if (i == length || goodForRle[i] != 0 || (i != 0 && goodForRle[i - 1] != 0) ||
                    !CollapseToStrideAverage((int)counts[i], (int)limit))
                {
                    if (stride >= 4 || (stride >= 3 && sum == 0))
                    {
                        uint count = (sum + stride / 2) / stride;
                        if (count < 1)
                            count = 1;
                        if (sum == 0)
                            count = 0;
                        for (uint k = 0; k < stride; k++)
                            counts[(int)(i - k - 1)] = count;
                    }

                    stride = 0;
                    sum = 0;
                    if (i < length - 3)
                        limit = (counts[i] + counts[i + 1] + counts[i + 2] + counts[i + 3] + 2) / 4;
                    else if (i < length)
                        limit = counts[i];
                    else
                        limit = 0;
                }

                stride++;
                if (i != length)
                {
                    sum += counts[i];
                    if (stride >= 4)
                        limit = (sum + stride / 2) / stride;
                }
            }
        }
    }

    /// <summary>Sorts by count, larger first, then by symbol, larger first; libwebp's CompareHuffmanTrees.</summary>
    private readonly struct NodeOrder : IComparer<HuffmanTreeNode>
    {
        public int Compare(HuffmanTreeNode a, HuffmanTreeNode b)
        {
            if (a.TotalCount != b.TotalCount)
                return a.TotalCount > b.TotalCount ? -1 : 1;
            return a.Value.CompareTo(b.Value);
        }
    }

    /// <summary>
    /// Builds a Huffman tree. When it is deeper than <paramref name="depthLimit"/>, every count is
    /// raised to a floor that doubles until it fits.
    /// </summary>
    private static void GenerateOptimalTree(ReadOnlySpan<uint> histogram, Span<HuffmanTreeNode> tree, int depthLimit, Span<byte> depths)
    {
        int sizeOriginal = 0;
        foreach (uint count in histogram)
        {
            if (count != 0)
                sizeOriginal++;
        }

        if (sizeOriginal == 0)
            return;

        var pool = tree[sizeOriginal..];
        for (uint countMin = 1; ; countMin *= 2)
        {
            int size = sizeOriginal;
            int index = 0;
            for (int j = 0; j < histogram.Length; j++)
            {
                if (histogram[j] == 0)
                    continue;
                tree[index++] = new HuffmanTreeNode
                {
                    TotalCount = histogram[j] < countMin ? countMin : histogram[j],
                    Value = j,
                    PoolIndexLeft = -1,
                    PoolIndexRight = -1
                };
            }

            tree[..size].Sort(new NodeOrder());

            if (size > 1)
            {
                int poolSize = 0;
                while (size > 1)
                {
                    pool[poolSize++] = tree[size - 1];
                    pool[poolSize++] = tree[size - 2];
                    uint count = pool[poolSize - 1].TotalCount + pool[poolSize - 2].TotalCount;
                    size -= 2;

                    int k = 0;
                    while (k < size && tree[k].TotalCount > count)
                        k++;
                    tree.Slice(k, size - k).CopyTo(tree.Slice(k + 1, size - k));
                    tree[k] = new HuffmanTreeNode
                    {
                        TotalCount = count,
                        Value = -1,
                        PoolIndexLeft = poolSize - 1,
                        PoolIndexRight = poolSize - 2
                    };
                    size++;
                }

                SetBitDepths(tree[0], pool, depths, 0);
            }
            else
            {
                depths[tree[0].Value] = 1;
            }

            int maxDepth = 0;
            foreach (byte d in depths)
                maxDepth = Math.Max(maxDepth, d);
            if (maxDepth <= depthLimit)
                break;
        }
    }

    private static void SetBitDepths(in HuffmanTreeNode node, ReadOnlySpan<HuffmanTreeNode> pool, Span<byte> depths, int level)
    {
        if (node.PoolIndexLeft >= 0)
        {
            SetBitDepths(pool[node.PoolIndexLeft], pool, depths, level + 1);
            SetBitDepths(pool[node.PoolIndexRight], pool, depths, level + 1);
        }
        else
        {
            depths[node.Value] = (byte)level;
        }
    }

    /// <summary>Canonical codes for the lengths, bit-reversed because the stream is written least significant bit first.</summary>
    private static void ConvertBitDepthsToSymbols(ReadOnlySpan<byte> lengths, Span<ushort> codes)
    {
        Span<int> depthCount = stackalloc int[MaxCodeLength + 1];
        Span<uint> nextCode = stackalloc uint[MaxCodeLength + 1];
        depthCount.Clear();
        foreach (byte length in lengths)
            depthCount[length]++;
        depthCount[0] = 0;
        nextCode[0] = 0;
        uint code = 0;
        for (int i = 1; i <= MaxCodeLength; i++)
        {
            code = (code + (uint)depthCount[i - 1]) << 1;
            nextCode[i] = code;
        }

        for (int i = 0; i < lengths.Length; i++)
        {
            int length = lengths[i];
            codes[i] = (ushort)ReverseBits(length, nextCode[length]++);
        }
    }

    private static uint ReverseBits(int count, uint bits)
    {
        uint result = 0;
        for (int i = 0; i < count; i++)
        {
            result = (result << 1) | (bits & 1);
            bits >>= 1;
        }

        return result;
    }

    /// <summary>
    /// Run-length codes a sequence of code lengths into code length symbols: 16 repeats the
    /// previous non-zero length, 17 and 18 write runs of zeros. Returns the number of tokens.
    /// </summary>
    public static int CompressLengths(ReadOnlySpan<byte> lengths, Span<HuffmanToken> tokens)
    {
        int count = 0;
        int previous = 8;
        int i = 0;
        while (i < lengths.Length)
        {
            int value = lengths[i];
            int k = i + 1;
            while (k < lengths.Length && lengths[k] == value)
                k++;
            int runs = k - i;
            if (value == 0)
            {
                count = RepeatedZeros(runs, tokens, count);
            }
            else
            {
                count = RepeatedValues(runs, tokens, count, value, previous);
                previous = value;
            }

            i += runs;
        }

        return count;
    }

    private static int RepeatedValues(int repetitions, Span<HuffmanToken> tokens, int count, int value, int previous)
    {
        if (value != previous)
        {
            tokens[count++] = new HuffmanToken { Code = (byte)value };
            repetitions--;
        }

        while (repetitions >= 1)
        {
            if (repetitions < 3)
            {
                for (int i = 0; i < repetitions; i++)
                    tokens[count++] = new HuffmanToken { Code = (byte)value };
                break;
            }

            if (repetitions < 7)
            {
                tokens[count++] = new HuffmanToken { Code = 16, ExtraBits = (byte)(repetitions - 3) };
                break;
            }

            tokens[count++] = new HuffmanToken { Code = 16, ExtraBits = 3 };
            repetitions -= 6;
        }

        return count;
    }

    private static int RepeatedZeros(int repetitions, Span<HuffmanToken> tokens, int count)
    {
        while (repetitions >= 1)
        {
            if (repetitions < 3)
            {
                for (int i = 0; i < repetitions; i++)
                    tokens[count++] = default;
                break;
            }

            if (repetitions < 11)
            {
                tokens[count++] = new HuffmanToken { Code = 17, ExtraBits = (byte)(repetitions - 3) };
                break;
            }

            if (repetitions < 139)
            {
                tokens[count++] = new HuffmanToken { Code = 18, ExtraBits = (byte)(repetitions - 11) };
                break;
            }

            tokens[count++] = new HuffmanToken { Code = 18, ExtraBits = 0x7F };
            repetitions -= 138;
        }

        return count;
    }
}
