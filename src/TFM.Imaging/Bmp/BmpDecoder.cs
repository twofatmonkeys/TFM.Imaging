using TFM.Imaging.Internal;

namespace TFM.Imaging.Bmp;

/// <summary>
/// Decodes BMP: Windows core, info and V2 to V5 headers and OS/2 1.x and 2.x headers; 1, 2, 4 and
/// 8-bit palette images, 16, 24 and 32-bit images with default or bit-field channel layouts, and
/// RLE4, RLE8 and OS/2 RLE24 compression; bottom-up and top-down.
/// </summary>
/// <remarks>
/// <para>
/// Palette images stay <see cref="ColourModel.Indexed"/> at their own depth. BMP rows are already
/// packed most significant bit first, as a PDF holds them, so those rows are copied. The palette
/// is padded with black to cover every index the depth allows, as browsers show an index past it.
/// Everything else is <see cref="ColourModel.Rgb"/> at 8 bits; a channel with fewer bits is scaled
/// to the full range, one with more keeps its high 8 bits.
/// </para>
/// <para>
/// Alpha comes from the fourth byte of a 32-bit pixel, or from an alpha bit mask. Many writers
/// leave that byte zero, so an image whose alpha is zero everywhere is opaque, as in browsers.
/// </para>
/// <para>
/// Pixels the data never writes are transparent, as in browsers: those an RLE delta or early end
/// of line or bitmap skips, and those past the end of data that stops early. A row of uncompressed
/// data is decoded when its pixels are all present, even without its padding. A file that ends
/// inside its headers or palette is <see cref="ImagingErrorKind.Corrupt"/>.
/// </para>
/// </remarks>
internal static class BmpDecoder
{
    public static DecodedImage Decode(ReadOnlyMemory<byte> data, ImageDecodeOptions options)
    {
        var span = data.Span;
        return Decode(span, BmpHeader.Read(span), options, icon: false);
    }

    /// <summary>
    /// Decodes the pixels <paramref name="header"/> describes. For an <paramref name="icon"/>, the
    /// AND mask that follows the colour rows makes its set pixels transparent, unless a 32-bit
    /// image carries alpha of its own, as Windows draws icons.
    /// </summary>
    internal static DecodedImage Decode(ReadOnlySpan<byte> span, in BmpHeader header, ImageDecodeOptions options, bool icon)
    {
        int width = header.Width, height = header.Height;
        var colour = header.IsIndexed ? ColourModel.Indexed : ColourModel.Rgb;
        int depth = header.IsIndexed ? header.BitsPerPixel : 8;
        int bitsPerPixel = header.IsIndexed ? depth : 24;
        bool dataAlpha = header.AlphaMask != 0 || icon;
        EnsureWithinLimits(options, width, height, bitsPerPixel, dataAlpha);

        int stride = (int)(((long)width * bitsPerPixel + 7) / 8);
        var coverage = new BmpCoverage();
        PooledBuffer? pixels = null;
        PooledBuffer? alpha = null;
        try
        {
            var source = span[header.PixelStart..];
            if (header.IsRle)
            {
                // Skipped pixels are never written, so they must start defined.
                pixels = PooledBuffer.RentCleared(stride * height);
                BmpRle.Decode(source, header, pixels.Span, stride, coverage);
            }
            else
            {
                pixels = PooledBuffer.Rent(stride * height);
                if (header.AlphaMask != 0)
                    alpha = PooledBuffer.Rent(width * height);
                BmpRows.Decode(source, header, pixels.Span, stride, alpha is null ? [] : alpha.Span, coverage);
            }

            // A writer that leaves the alpha byte zero everywhere means opaque, and in an icon
            // that the AND mask decides instead.
            bool alphaFromData = alpha is not null && alpha.Span.IndexOfAnyExcept((byte)0) >= 0;
            if (alpha is not null && !alphaFromData)
                alpha.Span.Fill(255);

            if (icon && !alphaFromData)
            {
                alpha ??= PooledBuffer.Rent(width * height);
                long colourBytes = ((long)width * header.BitsPerPixel + 31) / 32 * 4 * height;
                long maskStart = Math.Min(header.PixelStart + colourBytes, span.Length);
                ApplyAndMask(span[(int)maskStart..], width, height, header.TopDown, alpha.Span);
            }

            if (coverage.Any)
            {
                if (alpha is null)
                {
                    EnsureWithinLimits(options, width, height, bitsPerPixel, true);
                    alpha = PooledBuffer.Rent(width * height);
                    alpha.Span.Fill(255);
                }

                coverage.Clear(alpha.Span, width, height, header.TopDown);
            }

            // An alpha plane that is opaque everywhere is left out.
            if (alpha is not null && alpha.Span.IndexOfAnyExcept((byte)255) < 0)
            {
                alpha.Dispose();
                alpha = null;
            }

            var palette = header.IsIndexed ? ReadPalette(span, header, depth) : null;
            var image = new DecodedImage(ImageFormat.Bmp, width, height, colour, depth, pixels, alpha, palette,
                resolution: header.Resolution);
            pixels = null;
            alpha = null;
            return image;
        }
        finally
        {
            pixels?.Dispose();
            alpha?.Dispose();
        }
    }

    /// <summary>
    /// Sets alpha from an icon's AND mask: 1 bit per pixel, rows padded to 4 bytes, in the same
    /// row order as the colour rows; a set bit is transparent. Rows the data does not reach stay
    /// opaque, as Windows shows a truncated mask.
    /// </summary>
    private static void ApplyAndMask(ReadOnlySpan<byte> mask, int width, int height, bool topDown, Span<byte> alpha)
    {
        int maskStride = (width + 31) / 32 * 4;
        int rowBytes = (width + 7) / 8;
        alpha.Fill(255);
        for (int y = 0; y < height; y++)
        {
            long start = (long)y * maskStride;
            if (start + rowBytes > mask.Length)
                break;

            var row = mask.Slice((int)start, rowBytes);
            var target = alpha.Slice((topDown ? y : height - 1 - y) * width, width);
            for (int x = 0; x < width; x++)
            {
                if ((row[x >> 3] & (0x80 >> (x & 7))) != 0)
                    target[x] = 0;
            }
        }
    }

    /// <summary>The size from the headers. BMP has no EXIF.</summary>
    public static (int Width, int Height, ExifData? Exif) Identify(ReadOnlySpan<byte> span)
    {
        var header = BmpHeader.Read(span);
        return (header.Width, header.Height, null);
    }

    private static void EnsureWithinLimits(ImageDecodeOptions options, int width, int height, int bitsPerPixel, bool alpha)
    {
        options.EnsureWithinLimits(ImageFormat.Bmp, width, height, bitsPerPixel + (alpha ? 8 : 0));

        // The options may allow more than one array can hold; each plane is a single buffer.
        long pixels = ((long)width * bitsPerPixel + 7) / 8 * height;
        long plane = (long)width * height;
        if (pixels > Array.MaxLength || (alpha && plane > Array.MaxLength))
            throw ImagingException.LimitExceeded(ImageFormat.Bmp, $"The image is {width} x {height}, more than one buffer can hold.");
    }

    /// <summary>The palette as RGB triplets, padded with black to every index the depth allows.</summary>
    private static byte[] ReadPalette(ReadOnlySpan<byte> span, in BmpHeader header, int depth)
    {
        var palette = new byte[3 << depth];
        var entries = span.Slice(header.PaletteStart, header.PaletteCount * header.PaletteEntrySize);
        for (int i = 0, e = 0; i < header.PaletteCount; i++, e += header.PaletteEntrySize)
        {
            // Blue, green, red, and in 4-byte entries a reserved byte, which is not alpha.
            palette[3 * i] = entries[e + 2];
            palette[3 * i + 1] = entries[e + 1];
            palette[3 * i + 2] = entries[e];
        }

        return palette;
    }
}

/// <summary>
/// The pixels the data skipped, as ranges of pixel numbers in file order (row by row in the order
/// the file stores them). Writing only ever moves forward, so a skip is one contiguous range.
/// Nothing is allocated unless a pixel is skipped.
/// </summary>
internal sealed class BmpCoverage
{
    private List<(long Start, long End)>? _skips;

    public bool Any => _skips is not null;

    public void Skip(long start, long end)
    {
        if (end <= start)
            return;

        _skips ??= [];
        if (_skips.Count > 0 && _skips[^1].End == start)
            _skips[^1] = (_skips[^1].Start, end);
        else
            _skips.Add((start, end));
    }

    /// <summary>Makes the skipped pixels transparent in an alpha plane, which is top row first.</summary>
    public void Clear(Span<byte> alpha, int width, int height, bool topDown)
    {
        if (_skips is null)
            return;

        foreach (var (start, end) in _skips)
        {
            for (long at = start; at < end;)
            {
                int fileRow = (int)(at / width);
                int x = (int)(at % width);
                int count = (int)Math.Min(end - at, width - x);
                int row = topDown ? fileRow : height - 1 - fileRow;
                alpha.Slice(row * width + x, count).Clear();
                at += count;
            }
        }
    }
}
