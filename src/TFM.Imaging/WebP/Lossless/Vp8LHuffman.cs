// The table construction follows libwebp's src/utils/huffman_utils.c (BSD-3-Clause, see
// THIRD-PARTY-NOTICES.txt): a root table indexed by the next 8 bits, with second
// level tables for longer codes, which decodes nearly every symbol with one lookup.

using System.Runtime.CompilerServices;

namespace TFM.Imaging.WebP.Lossless;

/// <summary>
/// One entry of a Huffman lookup table. In a root table entry whose <see cref="Bits"/> exceed
/// the root width, <see cref="Value"/> is the offset from that entry to its second level table
/// and <see cref="Bits"/> is the root width plus that table's width.
/// </summary>
internal readonly struct HuffmanCode(byte bits, ushort value)
{
    public readonly byte Bits = bits;
    public readonly ushort Value = value;
}

/// <summary>The five Huffman codes that decode one region of an image, as offsets into the shared table.</summary>
internal struct HuffmanGroup
{
    public int Green;
    public int Red;
    public int Blue;
    public int Alpha;
    public int Distance;

    /// <summary>Red, blue and alpha each have a single symbol, so a literal reads only green.</summary>
    public bool IsTrivialLiteral;

    /// <summary>Every pixel is the same literal and no bits are read at all.</summary>
    public bool IsTrivialCode;

    /// <summary>For a trivial literal: alpha, red and blue in place (and green too for a trivial code).</summary>
    public uint LiteralArb;
}

/// <summary>Builds canonical Huffman lookup tables from code lengths.</summary>
internal static class Vp8LHuffman
{
    public const int MaxCodeLength = 15;

    /// <summary>Bits resolved by the root table.</summary>
    public const int RootBits = 8;

    /// <summary>
    /// Builds the table for the given code lengths, or with an empty <paramref name="table"/> only
    /// works out its size. Returns the table size, or 0 when the lengths do not describe a complete
    /// code (or describe no symbol at all), which makes the bitstream corrupt. A single symbol is
    /// a valid code that reads no bits.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int Build(Span<HuffmanCode> table, int rootBits, ReadOnlySpan<int> codeLengths, Span<ushort> sorted)
    {
        bool write = !table.IsEmpty;
        Span<int> count = stackalloc int[MaxCodeLength + 1];
        Span<int> offset = stackalloc int[MaxCodeLength + 1];
        count.Clear();

        foreach (int length in codeLengths)
        {
            if ((uint)length > MaxCodeLength)
                return 0;
            count[length]++;
        }

        if (count[0] == codeLengths.Length)
            return 0;

        offset[0] = 0;
        offset[1] = 0;
        for (int len = 1; len < MaxCodeLength; len++)
        {
            if (count[len] > 1 << len)
                return 0;
            offset[len + 1] = offset[len] + count[len];
        }

        // Symbols sorted by code length, then by symbol, which is canonical code order.
        for (int symbol = 0; symbol < codeLengths.Length; symbol++)
        {
            int length = codeLengths[symbol];
            if (length > 0)
                sorted[offset[length]++] = (ushort)symbol;
        }

        int totalSize = 1 << rootBits;

        // offset[MaxCodeLength] now counts every coded symbol.
        if (offset[MaxCodeLength] == 1)
        {
            if (write)
                table[..totalSize].Fill(new HuffmanCode(0, sorted[0]));
            return totalSize;
        }

        uint low = uint.MaxValue;
        uint mask = (uint)totalSize - 1;
        uint key = 0;
        int numNodes = 1;
        int numOpen = 1;
        int tableSize = totalSize;
        int tableStart = 0;
        int next = 0;

        int step = 2;
        for (int len = 1; len <= rootBits; len++, step <<= 1)
        {
            numOpen <<= 1;
            numNodes += numOpen;
            numOpen -= count[len];
            if (numOpen < 0)
                return 0;
            for (; count[len] > 0; count[len]--)
            {
                if (write)
                    Replicate(table, (int)key, step, tableSize, new HuffmanCode((byte)len, sorted[next]));
                next++;
                key = NextKey(key, len);
            }
        }

        step = 2;
        for (int len = rootBits + 1; len <= MaxCodeLength; len++, step <<= 1)
        {
            numOpen <<= 1;
            numNodes += numOpen;
            numOpen -= count[len];
            if (numOpen < 0)
                return 0;
            for (; count[len] > 0; count[len]--)
            {
                if ((key & mask) != low)
                {
                    tableStart += tableSize;
                    int tableBits = NextTableBits(count, len, rootBits);
                    tableSize = 1 << tableBits;
                    totalSize += tableSize;
                    low = key & mask;
                    if (write)
                        table[(int)low] = new HuffmanCode((byte)(tableBits + rootBits), (ushort)(tableStart - (int)low));
                }

                if (write)
                    Replicate(table, tableStart + (int)(key >> rootBits), step, tableSize, new HuffmanCode((byte)(len - rootBits), sorted[next]));
                next++;
                key = NextKey(key, len);
            }
        }

        // A complete code has exactly one node fewer than twice its leaves.
        return numNodes == 2 * offset[MaxCodeLength] - 1 ? totalSize : 0;
    }

    /// <summary>
    /// Returns the bit-reversed successor of a bit-reversed code of the given length, which is
    /// how canonical codes advance when the table is indexed by bits in stream order.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint NextKey(uint key, int length)
    {
        uint step = 1u << (length - 1);
        while ((key & step) != 0)
            step >>= 1;
        return step != 0 ? (key & (step - 1)) + step : key;
    }

    /// <summary>Stores <paramref name="code"/> at every <paramref name="step"/>th entry of a table of <paramref name="end"/> entries.</summary>
    private static void Replicate(Span<HuffmanCode> table, int start, int step, int end, HuffmanCode code)
    {
        do
        {
            end -= step;
            table[start + end] = code;
        }
        while (end > 0);
    }

    /// <summary>The width of the next second level table, from the lengths still to be placed.</summary>
    private static int NextTableBits(ReadOnlySpan<int> count, int length, int rootBits)
    {
        int left = 1 << (length - rootBits);
        while (length < MaxCodeLength)
        {
            left -= count[length];
            if (left <= 0)
                break;
            length++;
            left <<= 1;
        }

        return length - rootBits;
    }
}
