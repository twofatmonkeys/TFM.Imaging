using System.Buffers.Binary;

namespace TFM.Imaging.Gif;

/// <summary>
/// The GIF variant of LZW: variable width codes from 3 to 12 bits, least significant bit first,
/// carried in length prefixed sub-blocks, with a clear and an end code above the literals.
/// </summary>
/// <remarks>
/// A string is kept as 8-byte words rather than as a chain of single pixels. Each code has two
/// table words: the last (up to) eight pixels of its string, and its length together with the
/// code of the string that ends where that last word begins. A code is expanded by writing its
/// last word and stepping back a word at a time, so a string of up to eight pixels, which is
/// nearly all of them in a photograph, is one store, and a long run in a diagram is an eighth of
/// the steps a pixel chain takes. The row buffer is <see cref="RowSlack"/> bytes longer than a
/// row, so a string that runs past the end of a row is written whole and the overflow carried to
/// the next row.
/// </remarks>
internal static class GifLzwDecoder
{
    /// <summary>The number of codes a 12-bit table holds.</summary>
    public const int MaxCodes = 4096;

    /// <summary>The table words a decode needs: two per code.</summary>
    public const int TableLength = 2 * MaxCodes;

    /// <summary>
    /// The room a row buffer needs past the row: the longest string a code can stand for, and the
    /// rest of the word its last pixels are written as.
    /// </summary>
    public const int RowSlack = MaxCodes + sizeof(ulong);

    private const int MaxCodeSize = 12;

    // The second table word of a code: its string's length, then the code of the string made of
    // every whole word before its last, then its first pixel.
    private const int ParentShift = 16;
    private const int FirstShift = 32;

    /// <summary>
    /// Decodes the image data that starts at <paramref name="pos"/> (the first sub-block's length
    /// byte) and hands each completed row to <paramref name="writer"/>, stopping as soon as the
    /// writer has every row it needs. Data that ends early, a missing end code and a code that is
    /// not in the table all stop decoding quietly, as browsers do; the caller fills what is left.
    /// The row buffer must be at least the frame width plus <see cref="RowSlack"/> bytes and
    /// <paramref name="table"/> at least <see cref="TableLength"/> words.
    /// Returns the number of pixels of the unfinished row left at the start of the row buffer.
    /// </summary>
    public static int Decode(ReadOnlySpan<byte> data, int pos, int minCodeSize, Span<byte> row, int width,
        ref GifRowWriter writer, Span<ulong> table)
    {
        table = table[..TableLength];
        int clear = 1 << minCodeSize;
        int end = clear + 1;
        for (int i = 0; i < clear; i++)
        {
            table[2 * i] = (uint)i;
            table[2 * i + 1] = 1 | ((ulong)(uint)i << FirstShift);
        }

        int codeSize = minCodeSize + 1;
        int mask = (1 << codeSize) - 1;
        int next = clear + 2;
        int prev = -1;

        int blockEnd = pos;
        ulong bits = 0;
        int bitCount = 0;
        int x = 0;

        while (true)
        {
            if (bitCount < codeSize)
            {
                if (blockEnd - pos >= sizeof(uint))
                {
                    // Fewer than 12 bits are held here, so 32 more always fit.
                    bits |= (ulong)BinaryPrimitives.ReadUInt32LittleEndian(data[pos..]) << bitCount;
                    pos += sizeof(uint);
                    bitCount += 32;
                }
                else
                {
                    do
                    {
                        if (pos < blockEnd)
                        {
                            bits |= (ulong)data[pos++] << bitCount;
                            bitCount += 8;
                            continue;
                        }

                        // The sub-block is used up: the next byte is the length of the next one. A zero
                        // length is the terminator, which before the end code means the data stops short.
                        if (pos >= data.Length)
                            return x;
                        int size = data[pos++];
                        if (size == 0)
                            return x;
                        blockEnd = Math.Min(pos + size, data.Length);
                    }
                    while (bitCount < codeSize);
                }
            }

            int code = (int)bits & mask;
            bits >>= codeSize;
            bitCount -= codeSize;

            if (code == clear)
            {
                codeSize = minCodeSize + 1;
                mask = (1 << codeSize) - 1;
                next = clear + 2;
                prev = -1;
                continue;
            }

            if (code == end)
                return x;

            int count;
            if (prev < 0)
            {
                // The first code after a clear (or at the start, for encoders that omit the
                // leading clear) must be a literal: the table holds nothing else yet.
                if (code > end)
                    return x;
                row[x] = (byte)code;
                count = 1;
            }
            else if (code < next)
            {
                ulong info = table[2 * code + 1];
                count = (ushort)info;
                Expand(table, code, row, x, count);

                // The new string is the previous one followed by this one's first pixel.
                if (next < MaxCodes)
                {
                    Define(table, next, prev, (byte)(info >> FirstShift));
                    next++;
                    if (next == 1 << codeSize && codeSize < MaxCodeSize)
                        mask = (1 << ++codeSize) - 1;
                }
            }
            else if (code == next)
            {
                // The code the encoder has just added and the decoder has not: it is the previous
                // string followed by that string's own first pixel.
                ulong info = table[2 * prev + 1];
                count = (ushort)info + 1;
                Define(table, next, prev, (byte)(info >> FirstShift));
                Expand(table, code, row, x, count);
                next++;
                if (next == 1 << codeSize && codeSize < MaxCodeSize)
                    mask = (1 << ++codeSize) - 1;
            }
            else
            {
                // A code beyond the table: the data is damaged from here on.
                return x;
            }

            // A full table without a clear is legal (a "deferred clear"): next stays at 4096, no
            // more codes are added, and decoding carries on with 12-bit codes.
            prev = code;
            x += count;

            if (x >= width)
            {
                int start = 0;
                do
                {
                    writer.Write(row.Slice(start, width));
                    if (writer.Done)
                        return 0;
                    start += width;
                }
                while (x - start >= width);

                // At most one string's worth of pixels runs past the last full row; carry them to
                // the start of the buffer once, rather than shifting after every row.
                x -= start;
                if (x > 0)
                    row.Slice(start, x).CopyTo(row);
            }
        }
    }

    /// <summary>Adds the string of <paramref name="prefix"/> followed by <paramref name="pixel"/> as <paramref name="code"/>.</summary>
    private static void Define(Span<ulong> table, int code, int prefix, byte pixel)
    {
        ulong info = table[2 * prefix + 1];
        int length = (ushort)info;
        int inLastWord = length & 7;
        if (inLastWord != 0)
        {
            // The pixel joins the prefix's last word, and the words before it are the same.
            table[2 * code] = table[2 * prefix] | ((ulong)pixel << (8 * inLastWord));
            table[2 * code + 1] = info + 1;
        }
        else
        {
            // The prefix is a whole number of words, so the pixel starts a new one after it.
            table[2 * code] = pixel;
            table[2 * code + 1] = (info & ~0xFFFF_FFFFUL) | ((ulong)(uint)prefix << ParentShift) | (uint)(length + 1);
        }
    }

    /// <summary>
    /// Writes the <paramref name="count"/> pixels of a code's string at <paramref name="x"/>: its
    /// last word first, then back a word at a time through the strings it extends. The last word
    /// may be partly zero bytes past the string, which later strings overwrite.
    /// </summary>
    private static void Expand(ReadOnlySpan<ulong> table, int code, Span<byte> row, int x, int count)
    {
        int at = x + ((count - 1) & ~7);
        BinaryPrimitives.WriteUInt64LittleEndian(row[at..], table[2 * code]);
        while (at > x)
        {
            code = (ushort)(table[2 * code + 1] >> ParentShift);
            at -= sizeof(ulong);
            BinaryPrimitives.WriteUInt64LittleEndian(row[at..], table[2 * code]);
        }
    }
}
