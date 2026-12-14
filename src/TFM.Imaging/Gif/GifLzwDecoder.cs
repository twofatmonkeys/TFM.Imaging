namespace TFM.Imaging.Gif;

/// <summary>
/// The GIF variant of LZW: variable width codes from 3 to 12 bits, least significant bit first,
/// carried in length prefixed sub-blocks, with a clear and an end code above the literals.
/// </summary>
/// <remarks>
/// The table holds each code's prefix code, last pixel and string length. Knowing the length up
/// front lets a string be written straight into the row buffer from its last pixel back to its
/// first by walking the prefix chain, so there is no stack to copy from and nothing is allocated
/// per code. The row buffer is <see cref="MaxStringLength"/> bytes longer than a row, so a string
/// that runs past the end of a row is written whole and the overflow carried to the next row.
/// </remarks>
internal static class GifLzwDecoder
{
    /// <summary>The number of codes a 12-bit table holds.</summary>
    public const int MaxCodes = 4096;

    /// <summary>The longest string a code can stand for, so the slack a row buffer needs.</summary>
    public const int MaxStringLength = MaxCodes;

    private const int MaxCodeSize = 12;

    /// <summary>
    /// Decodes the image data that starts at <paramref name="pos"/> (the first sub-block's length
    /// byte) and hands each completed row to <paramref name="writer"/>, stopping as soon as the
    /// writer has every row it needs. Data that ends early, a missing end code and a code that is
    /// not in the table all stop decoding quietly, as browsers do; the caller fills what is left.
    /// The row buffer must be at least the frame width plus <see cref="MaxStringLength"/> bytes.
    /// Returns the number of pixels of the unfinished row left at the start of the row buffer.
    /// </summary>
    public static int Decode(ReadOnlySpan<byte> data, int pos, int minCodeSize, Span<byte> row, int width,
        ref GifRowWriter writer, Span<ushort> prefix, Span<ushort> length, Span<byte> suffix)
    {
        int clear = 1 << minCodeSize;
        int end = clear + 1;
        for (int i = 0; i < clear; i++)
            length[i] = 1;

        int codeSize = minCodeSize + 1;
        int mask = (1 << codeSize) - 1;
        int next = clear + 2;
        int prev = -1;

        int blockEnd = pos;
        uint bits = 0;
        int bitCount = 0;
        int x = 0;

        while (true)
        {
            while (bitCount < codeSize)
            {
                if (pos < blockEnd)
                {
                    bits |= (uint)data[pos++] << bitCount;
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

            int code = (int)(bits & (uint)mask);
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
                count = length[code];
                int c = code;
                for (int i = x + count - 1; i > x; i--)
                {
                    row[i] = suffix[c];
                    c = prefix[c];
                }

                // The chain ends at a literal, whose code is its pixel.
                row[x] = (byte)c;

                if (next < MaxCodes)
                {
                    prefix[next] = (ushort)prev;
                    suffix[next] = (byte)c;
                    length[next] = (ushort)(length[prev] + 1);
                    next++;
                    if (next == 1 << codeSize && codeSize < MaxCodeSize)
                        mask = (1 << ++codeSize) - 1;
                }
            }
            else if (code == next)
            {
                // The code the encoder has just added and the decoder has not: it is the previous
                // string followed by that string's own first pixel.
                count = length[prev] + 1;
                int c = prev;
                for (int i = x + count - 2; i > x; i--)
                {
                    row[i] = suffix[c];
                    c = prefix[c];
                }

                row[x] = (byte)c;
                row[x + count - 1] = (byte)c;

                prefix[next] = (ushort)prev;
                suffix[next] = (byte)c;
                length[next] = (ushort)count;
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
}
