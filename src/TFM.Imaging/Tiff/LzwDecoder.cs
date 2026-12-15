using System.Buffers;
using System.Buffers.Binary;

namespace TFM.Imaging.Tiff;

/// <summary>
/// Decodes TIFF LZW data: codes written most significant bit first, widening one code early
/// (at 511, 1023 and 2047 rather than 512, 1024 and 2048), as TIFF 6.0 specifies.
/// </summary>
/// <remarks>
/// Every string in the table is a copy of bytes already written to the output (the previous
/// string plus the first byte of the one after it), so an entry is just an output offset and a
/// length and expanding a code is one copy. Photographs compress to millions of strings of two or
/// three bytes, so the work per code matters more than the work per byte: codes are taken from a
/// 64-bit buffer refilled four bytes at a time, an entry is one table word, and a literal or a
/// string of up to eight bytes is written as a single 8-byte word without branching on which it
/// is. The table is rented once per image and reused for every strip.
/// </remarks>
internal sealed class LzwDecoder : IDisposable
{
    private const int ClearCode = 256;
    private const int EndCode = 257;
    private const int FirstCode = 258;
    private const int MaxCodes = 4096;

    /// <summary>Bits of a table word that hold a string's length; the rest hold its offset in the output.</summary>
    private const int LengthBits = 16;

    private ulong[]? _entries = RentTable();

    /// <summary>
    /// The literals are given entries too, each one byte long, so the decode loop looks every
    /// code up the same way. Their offset is never used for a copy; see the loop.
    /// </summary>
    private static ulong[] RentTable()
    {
        var entries = ArrayPool<ulong>.Shared.Rent(MaxCodes);
        entries.AsSpan(0, ClearCode).Fill(1);
        return entries;
    }

    /// <summary>
    /// Fills <paramref name="output"/> from one strip or tile of LZW data. Data beyond what fills
    /// the output is ignored, which bounds the work whatever the data claims; data that ends
    /// before the output is full is <see cref="ImagingErrorKind.Corrupt"/>.
    /// </summary>
    public void Decode(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var entries = (_entries ?? throw new ObjectDisposedException(nameof(LzwDecoder))).AsSpan(0, MaxCodes);

        // Old libtiff wrote a pre-TIFF 6.0 variant with codes least significant bit first. Its
        // first code is a clear code too, which reads as a zero byte followed by an odd byte.
        if (input.Length >= 2 && input[0] == 0 && (input[1] & 1) != 0)
            throw ImagingException.Unsupported(ImageFormat.Tiff, "The TIFF uses the old-style (pre TIFF 6.0) LZW variant, which is not supported.");

        int inPos = 0;
        ulong bits = 0;
        int bitCount = 0;
        int width = 9;
        int next = FirstCode;
        int pos = 0;
        int previous = -1;
        int previousStart = 0;
        int previousLength = 0;

        while (pos < output.Length)
        {
            if (bitCount < width)
            {
                if (input.Length - inPos >= sizeof(uint))
                {
                    // At most 11 bits are held here, so 32 more always fit.
                    bits = (bits << 32) | BinaryPrimitives.ReadUInt32BigEndian(input[inPos..]);
                    inPos += sizeof(uint);
                    bitCount += 32;
                }
                else
                {
                    do
                    {
                        if (inPos >= input.Length)
                            throw Short(pos, output.Length);
                        bits = (bits << 8) | input[inPos++];
                        bitCount += 8;
                    }
                    while (bitCount < width);
                }
            }

            bitCount -= width;
            int code = (int)(bits >> bitCount) & ((1 << width) - 1);

            if (code == ClearCode)
            {
                width = 9;
                next = FirstCode;
                previous = -1;
                continue;
            }

            if (code == EndCode)
                throw Short(pos, output.Length);

            int start = pos;
            int length;
            if (previous < 0)
            {
                if (code > 255)
                    throw ImagingException.Corrupt(ImageFormat.Tiff, "The LZW data has a string code straight after a clear code.");
                output[pos++] = (byte)code;
                length = 1;
            }
            else
            {
                if (code < next)
                {
                    ulong entry = entries[code];
                    length = (int)(entry & ((1 << LengthBits) - 1));
                    int from = (int)(entry >> LengthBits);
                    if (length <= sizeof(ulong) && output.Length - pos >= sizeof(ulong))
                    {
                        // A string ends at or before pos, so all of its bytes are written, and
                        // one of up to eight bytes is copied as a single word: what follows it in
                        // the word is scratch that the next strings overwrite. Whether a code is
                        // a literal or a string is close to a coin toss in a photograph, so that
                        // choice is a mask rather than a branch: a literal's word is its code.
                        ulong literal = (ulong)((long)(code - ClearCode) >> 63);
                        ulong word = BinaryPrimitives.ReadUInt64LittleEndian(output[from..]);
                        BinaryPrimitives.WriteUInt64LittleEndian(output[pos..], (word & ~literal) | ((ulong)(uint)code & literal));
                        pos += length;
                    }
                    else if (code < ClearCode)
                    {
                        output[pos++] = (byte)code;
                    }
                    else
                    {
                        int copy = Math.Min(length, output.Length - pos);
                        output.Slice(from, copy).CopyTo(output[pos..]);
                        pos += copy;
                    }
                }
                else if (code == next)
                {
                    // The code being defined right now: the previous string plus its own first byte.
                    length = previousLength + 1;
                    int copy = Math.Min(previousLength, output.Length - pos);
                    output.Slice(previousStart, copy).CopyTo(output[pos..]);
                    pos += copy;
                    if (pos < output.Length)
                        output[pos++] = output[previousStart];
                }
                else
                {
                    throw ImagingException.Corrupt(ImageFormat.Tiff, "The LZW data refers to a code not yet defined.");
                }

                // The new entry is the previous string followed by this string's first byte,
                // which is exactly the output from the previous string's start.
                if (next < MaxCodes)
                {
                    entries[next] = ((ulong)(uint)previousStart << LengthBits) | (uint)(previousLength + 1);
                    next++;
                    if (next == (1 << width) - 1 && width < 12)
                        width++;
                }
            }

            previous = code;
            previousStart = start;
            previousLength = length;
        }
    }

    public void Dispose()
    {
        if (_entries is not null)
            ArrayPool<ulong>.Shared.Return(_entries);
        _entries = null;
    }

    private static ImagingException Short(int produced, int expected) =>
        ImagingException.Corrupt(ImageFormat.Tiff, $"The LZW data ends after {produced:N0} of the {expected:N0} bytes expected.");
}
