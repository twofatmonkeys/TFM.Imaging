// The alpha filters and unfilters reproduce libwebp 1.6.0's src/dsp/filters.c; the encoding side
// is ported from src/enc/alpha_enc.c (EncodeAlphaInternal, GetFilterMap, ApplyFiltersAndEncode)
// and src/utils/filters_utils.c (WebPEstimateBestFilter).
// Copyright 2011 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

using TFM.Imaging.Internal;
using TFM.Imaging.WebP.Lossless;

namespace TFM.Imaging.WebP;

/// <summary>
/// The ALPH chunk, the alpha plane of a lossy frame. Decoding: raw or VP8L compressed (alpha in
/// the green channel), then un-filtered by one of four predictors exactly as libwebp's unfilters
/// do. Encoding: what libwebp writes with its default alpha settings (lossless compression,
/// quality 100 so no level reduction, fast filter choice).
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

    /// <summary>The filters of an ALPH chunk, as its header numbers them (WEBP_FILTER_TYPE).</summary>
    public const int FilterNone = 0, FilterHorizontal = 1, FilterVertical = 2, FilterGradient = 3;

    // GetFilterMap: with this few levels no filter is estimated, and with more than the second
    // the unfiltered plane is tried as well as the estimated filter, whatever the method.
    private const int MinColoursForFilterNone = 16;
    private const int MaxColoursForFilterNone = 192;

    /// <summary>
    /// Encodes an alpha plane as the payload of an ALPH chunk, header byte included, as libwebp
    /// does at <paramref name="method"/> with <c>alpha_filtering</c> 1 (fast), its default: one
    /// filter is picked by <see cref="ChooseFilter"/>, the plane without a filter is coded too
    /// when that says so, and the smaller wins (the unfiltered one on a tie). Each is VP8L
    /// compressed, or stored as it is if that came out larger. The caller disposes the stream.
    /// </summary>
    public static PooledStream Encode(ReadOnlySpan<byte> plane, int width, int height, int method)
    {
        var (filter, tryNone) = ChooseFilter(plane, width, height, method);
        if (filter == FilterNone)
            return EncodeTrial(plane, width, height, method, FilterNone);

        using var filtered = PooledBuffer.Rent(width * height);
        Filter(plane, width, height, filter, filtered.Span);
        var best = EncodeTrial(filtered.Span, width, height, method, filter);
        if (!tryNone)
            return best;

        var none = EncodeTrial(plane, width, height, method, FilterNone);
        if (best.Length < none.Length)
        {
            none.Dispose();
            return best;
        }

        best.Dispose();
        return none;
    }

    // EncodeAlphaInternal: the header byte (compression, filter in bits 2 and 3, no
    // pre-processing), then the VP8L stream, or the bytes themselves when the stream is larger.
    private static PooledStream EncodeTrial(ReadOnlySpan<byte> data, int width, int height, int method, int filter)
    {
        int count = width * height;
        var stream = new PooledStream(count / 8 + 1);
        stream.WriteByte((byte)(LosslessCompression | filter << 2));
        if (Vp8LEncoder.EncodeAlphaStream(data, width, height, method, stream) <= count)
            return stream;

        stream.Dispose();
        var raw = new PooledStream(count + 1);
        raw.WriteByte((byte)(NoCompression | filter << 2));
        raw.Write(data);
        return raw;
    }

    /// <summary>
    /// libwebp's GetFilterMap for the fast setting: the filter to try (none for a plane of at
    /// most 16 levels, else <see cref="EstimateBestFilter"/>'s) and whether to try the plane
    /// unfiltered as well, which is so from method 4 and for a plane of more than 192 levels.
    /// </summary>
    internal static (int Filter, bool TryNone) ChooseFilter(ReadOnlySpan<byte> plane, int width, int height, int method)
    {
        Span<bool> seen = stackalloc bool[256];
        seen.Clear();
        foreach (byte value in plane[..(width * height)])
            seen[value] = true;
        int colours = seen.Count(true);
        int filter = colours <= MinColoursForFilterNone ? FilterNone : EstimateBestFilter(plane, width, height);
        return (filter, method > 3 || colours > MaxColoursForFilterNone);
    }

    /// <summary>
    /// libwebp's WebPEstimateBestFilter: over every other pixel of every other row, notes which
    /// sixteenths of the range each predictor's error falls in (none predicts a running mean of
    /// the row), and picks the predictor whose errors are the smallest set, the lower number on a tie.
    /// </summary>
    internal static int EstimateBestFilter(ReadOnlySpan<byte> plane, int width, int height)
    {
        const int levels = 16;
        Span<bool> bins = stackalloc bool[4 * levels];
        bins.Clear();
        for (int j = 2; j < height - 1; j += 2)
        {
            var above = plane.Slice((j - 1) * width, width);
            var p = plane.Slice(j * width, width);
            int mean = p[0];
            for (int i = 2; i < width - 1; i += 2)
            {
                int value = p[i];
                int gradient = p[i - 1] + above[i] - above[i - 1];
                gradient = (gradient & ~0xFF) == 0 ? gradient : gradient < 0 ? 0 : 255;
                bins[FilterNone * levels + (Math.Abs(value - mean) >> 4)] = true;
                bins[FilterHorizontal * levels + (Math.Abs(value - p[i - 1]) >> 4)] = true;
                bins[FilterVertical * levels + (Math.Abs(value - above[i]) >> 4)] = true;
                bins[FilterGradient * levels + (Math.Abs(value - gradient) >> 4)] = true;
                mean = (3 * mean + value + 2) >> 2;
            }
        }

        int best = FilterNone, bestScore = int.MaxValue;
        for (int filter = FilterNone; filter <= FilterGradient; filter++)
        {
            int score = 0;
            for (int i = 0; i < levels; i++)
            {
                if (bins[filter * levels + i])
                    score += i;
            }

            if (score < bestScore)
            {
                bestScore = score;
                best = filter;
            }
        }

        return best;
    }

    /// <summary>
    /// Applies an alpha prediction filter (1 to 3) to <paramref name="plane"/>, writing each
    /// pixel's difference from its prediction, modulo 256, to <paramref name="filtered"/>: the
    /// inverse of <see cref="Unfilter"/>, with the same predictions.
    /// </summary>
    internal static void Filter(ReadOnlySpan<byte> plane, int width, int height, int filter, Span<byte> filtered)
    {
        // The first row of every filter predicts from the left, and its first pixel is kept.
        filtered[0] = plane[0];
        for (int x = 1; x < width; x++)
            filtered[x] = (byte)(plane[x] - plane[x - 1]);

        for (int y = 1; y < height; y++)
        {
            var prev = plane.Slice((y - 1) * width, width);
            var row = plane.Slice(y * width, width);
            var output = filtered.Slice(y * width, width);
            switch (filter)
            {
                case FilterHorizontal:
                    output[0] = (byte)(row[0] - prev[0]);
                    for (int x = 1; x < row.Length; x++)
                        output[x] = (byte)(row[x] - row[x - 1]);
                    break;
                case FilterVertical:
                    for (int x = 0; x < row.Length; x++)
                        output[x] = (byte)(row[x] - prev[x]);
                    break;
                default:
                    output[0] = (byte)(row[0] - prev[0]);
                    for (int x = 1; x < row.Length; x++)
                    {
                        int g = row[x - 1] + prev[x] - prev[x - 1];
                        int predicted = (g & ~0xFF) == 0 ? g : g < 0 ? 0 : 255;
                        output[x] = (byte)(row[x] - predicted);
                    }

                    break;
            }
        }
    }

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
