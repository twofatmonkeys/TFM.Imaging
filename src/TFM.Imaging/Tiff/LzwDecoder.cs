using System.Buffers;

namespace TFM.Imaging.Tiff;

/// <summary>
/// Decodes TIFF LZW data: codes written most significant bit first, widening one code early
/// (at 511, 1023 and 2047 rather than 512, 1024 and 2048), as TIFF 6.0 specifies.
/// </summary>
/// <remarks>
/// Every string in the table is a copy of bytes already written to the output (the previous
/// string plus the first byte of the one after it), so an entry is just an output offset and a
/// length and expanding a code is one span copy. The two tables are rented once per image and
/// reused for every strip.
/// </remarks>
internal sealed class LzwDecoder : IDisposable
{
    private const int ClearCode = 256;
    private const int EndCode = 257;
    private const int FirstCode = 258;
    private const int MaxCodes = 4096;

    private int[]? _offsets = ArrayPool<int>.Shared.Rent(MaxCodes);
    private int[]? _lengths = ArrayPool<int>.Shared.Rent(MaxCodes);

    /// <summary>
    /// Fills <paramref name="output"/> from one strip or tile of LZW data. Data beyond what fills
    /// the output is ignored, which bounds the work whatever the data claims; data that ends
    /// before the output is full is <see cref="ImagingErrorKind.Corrupt"/>.
    /// </summary>
    public void Decode(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var offsets = _offsets ?? throw new ObjectDisposedException(nameof(LzwDecoder));
        var lengths = _lengths!;

        // Old libtiff wrote a pre-TIFF 6.0 variant with codes least significant bit first. Its
        // first code is a clear code too, which reads as a zero byte followed by an odd byte.
        if (input.Length >= 2 && input[0] == 0 && (input[1] & 1) != 0)
            throw ImagingException.Unsupported(ImageFormat.Tiff, "The TIFF uses the old-style (pre TIFF 6.0) LZW variant, which is not supported.");

        int inPos = 0;
        uint bits = 0;
        int bitCount = 0;
        int width = 9;
        int next = FirstCode;
        int pos = 0;
        int previous = -1;
        int previousStart = 0;
        int previousLength = 0;

        while (pos < output.Length)
        {
            while (bitCount < width)
            {
                if (inPos >= input.Length)
                    throw Short(pos, output.Length);
                bits = (bits << 8) | input[inPos++];
                bitCount += 8;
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
                if (code < 256)
                {
                    output[pos++] = (byte)code;
                    length = 1;
                }
                else if (code < next)
                {
                    length = lengths[code];
                    int copy = Math.Min(length, output.Length - pos);
                    output.Slice(offsets[code], copy).CopyTo(output[pos..]);
                    pos += copy;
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
                    offsets[next] = previousStart;
                    lengths[next] = previousLength + 1;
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
        if (_offsets is not null)
            ArrayPool<int>.Shared.Return(_offsets);
        if (_lengths is not null)
            ArrayPool<int>.Shared.Return(_lengths);
        _offsets = null;
        _lengths = null;
    }

    private static ImagingException Short(int produced, int expected) =>
        ImagingException.Corrupt(ImageFormat.Tiff, $"The LZW data ends after {produced:N0} of the {expected:N0} bytes expected.");
}
