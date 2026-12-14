// The alpha unfilters reproduce libwebp's src/dsp/filters.c (BSD-3-Clause, see THIRD-PARTY-NOTICES.txt).

using TFM.Imaging.WebP.Lossless;

namespace TFM.Imaging.WebP;

/// <summary>
/// Decodes an ALPH chunk, the alpha plane of a lossy frame: raw or VP8L compressed (alpha in the
/// green channel), then un-filtered by one of four predictors exactly as libwebp's unfilters do.
/// </summary>
/// <remarks>
/// The pre-processing field is informative (it says the encoder reduced alpha levels) and is
/// ignored, which is also what libwebp does unless dithering is asked for. The reserved bits are
/// ignored as the spec requires.
/// </remarks>
internal static class WebPAlpha
{
    private const int NoCompression = 0;
    private const int LosslessCompression = 1;

    /// <summary>The compression method in the chunk's first byte.</summary>
    public static int CompressionOf(ReadOnlySpan<byte> chunk) => chunk.IsEmpty ? -1 : chunk[0] & 0x03;

    /// <summary>The filtering method in the chunk's first byte: 0 none, 1 horizontal, 2 vertical, 3 gradient.</summary>
    public static int FilterOf(ReadOnlySpan<byte> chunk) => chunk.IsEmpty ? -1 : (chunk[0] >> 2) & 0x03;

    /// <summary>
    /// Decodes the chunk payload into <paramref name="alpha"/>, <paramref name="width"/> by
    /// <paramref name="height"/>. A VP8L compressed plane may hold <paramref name="budget"/> bytes
    /// at once for its working buffers.
    /// </summary>
    public static void Decode(ReadOnlySpan<byte> chunk, int width, int height, Span<byte> alpha, long budget)
    {
        if (chunk.IsEmpty)
            throw ImagingException.Corrupt(ImageFormat.WebP, "The alpha chunk is empty.");

        int count = width * height;
        var plane = alpha[..count];
        var stream = chunk[1..];
        switch (CompressionOf(chunk))
        {
            case NoCompression:
                if (stream.Length < count)
                    throw ImagingException.Corrupt(ImageFormat.WebP, $"The raw alpha chunk holds {stream.Length:N0} bytes for {count:N0} pixels.");
                stream[..count].CopyTo(plane);
                break;
            case LosslessCompression:
                Vp8LDecoder.DecodeGreen(stream, width, height, plane, budget);
                break;
            default:
                throw ImagingException.Corrupt(ImageFormat.WebP, $"The alpha chunk uses compression method {CompressionOf(chunk)}, which is not defined.");
        }

        Unfilter(plane, width, height, FilterOf(chunk));
    }

    /// <summary>
    /// Undoes the alpha prediction in place. The first row of every filter predicts from the left
    /// (starting at 0); after it, horizontal predicts from the left starting with the pixel above,
    /// vertical from above, and gradient from left + above - above-left clamped to 0..255.
    /// </summary>
    private static void Unfilter(Span<byte> plane, int width, int height, int filter)
    {
        if (filter == 0)
            return;

        var first = plane[..width];
        byte left = 0;
        for (int x = 0; x < width; x++)
            left = first[x] = (byte)(left + first[x]);

        for (int y = 1; y < height; y++)
        {
            var prev = plane.Slice((y - 1) * width, width);
            var row = plane.Slice(y * width, width);
            switch (filter)
            {
                case 1:
                    left = prev[0];
                    for (int x = 0; x < width; x++)
                        left = row[x] = (byte)(left + row[x]);
                    break;
                case 2:
                    for (int x = 0; x < width; x++)
                        row[x] = (byte)(prev[x] + row[x]);
                    break;
                default:
                {
                    int topLeft = prev[0];
                    int l = topLeft;
                    for (int x = 0; x < width; x++)
                    {
                        int top = prev[x];
                        int g = l + top - topLeft;
                        int predicted = (g & ~0xFF) == 0 ? g : g < 0 ? 0 : 255;
                        l = row[x] = (byte)(row[x] + predicted);
                        topLeft = top;
                    }

                    break;
                }
            }
        }
    }
}
