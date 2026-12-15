using TFM.Imaging.Internal;

namespace TFM.Imaging.Pixels;

/// <summary>
/// Turns decoded images into working pixels, and working pixels into another layout. Each choice
/// (colour model, bit depth, kind of transparency) is made once per image; the loops run over rows.
/// </summary>
internal static class PixelConverter
{
    /// <summary>
    /// Expands a decoded image to 8 bits per sample: grey stays grey unless there is transparency,
    /// palettes are looked up, CMYK is converted naively (not colour managed, the same arithmetic
    /// as Pillow: each of red, green and blue is 255 minus its ink plus black, clipped), and alpha
    /// comes from the alpha plane or the colour key.
    /// </summary>
    /// <param name="image">A decoded image holding samples, not encoded data.</param>
    /// <param name="maxBytes">The most bytes the working pixels may take.</param>
    public static PixelImage ToPixels(DecodedImage image, long maxBytes)
    {
        if (image.Encoded is not null)
            throw new InvalidOperationException($"The image is held encoded ({image.Encoded.Kind}); decode it with AllowEncoded off to get its pixels.");

        bool transparent = image.HasAlpha || image.ColourKey is not null;
        var layout = transparent ? PixelLayout.Rgba8 : image.Colour == ColourModel.Grey ? PixelLayout.Grey8 : PixelLayout.Rgb8;
        long bytes = (long)image.Width * image.Height * PixelImage.BytesPer(layout);
        if (bytes > maxBytes)
            throw ImagingException.LimitExceeded(image.Source, $"The image's working pixels would need {bytes:N0} bytes, more than the {maxBytes:N0} allowed.");
        if (bytes > Array.MaxLength)
            throw ImagingException.LimitExceeded(image.Source, $"The image's working pixels would need {bytes:N0} bytes, more than one buffer can hold.");

        var result = PixelImage.CreateUninitialised(image.Width, image.Height, layout, image.Exif?.Orientation ?? ImageOrientation.TopLeft);
        try
        {
            Fill(image, result);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static void Fill(DecodedImage image, PixelImage result)
    {
        int width = image.Width, height = image.Height, bpc = image.BitsPerComponent, stride = image.Stride;
        var colour = image.Colour;
        var pixels = image.Pixels.Span;
        var target = result.Span;
        int targetStride = result.Stride;

        // A grey sample of fewer than 8 bits scales to the full range: v * 255 / max is exact for
        // 1, 2 and 4 bits (255 is a multiple of 1, 3 and 15).
        Span<byte> levels = stackalloc byte[256];
        int max = (1 << bpc) - 1;
        for (int v = 0; v <= max; v++)
            levels[v] = (byte)(v * 255 / max);

        // The palette padded to 256 entries, so an index past it reads black, as browsers show it.
        Span<byte> palette = stackalloc byte[256 * 3];
        palette.Clear();
        if (colour == ColourModel.Indexed)
        {
            var source = image.Palette.Span;
            source[..Math.Min(source.Length, palette.Length)].CopyTo(palette);
        }

        if (result.Layout == PixelLayout.Grey8)
        {
            for (int y = 0; y < height; y++)
                GreyRow(pixels.Slice(y * stride, stride), bpc, levels, target.Slice(y * targetStride, width), width);
            return;
        }

        if (result.Layout == PixelLayout.Rgb8)
        {
            for (int y = 0; y < height; y++)
                ColourRow(pixels.Slice(y * stride, stride), colour, bpc, levels, palette, target.Slice(y * targetStride, targetStride), width);
            return;
        }

        // Rgba8: colour into a scratch row, alpha from the plane or the key, then interleaved.
        var alphaPlane = image.Alpha.Span;
        Span<int> key = stackalloc int[8];
        int components = image.ComponentCount;
        if (image.ColourKey is { } colourKey)
        {
            for (int i = 0; i < colourKey.Ranges.Count; i++)
                key[i] = colourKey.Ranges[i];
        }

        using var scratch = PooledBuffer.Rent(width * 4);
        var rgbRow = scratch.Span[..(width * 3)];
        var keyRow = scratch.Span.Slice(width * 3, width);
        for (int y = 0; y < height; y++)
        {
            var source = pixels.Slice(y * stride, stride);
            ColourRow(source, colour, bpc, levels, palette, rgbRow, width);
            ReadOnlySpan<byte> alphaRow = alphaPlane.IsEmpty
                ? KeyRow(source, bpc, components, key, keyRow, width)
                : alphaPlane.Slice(y * width, width);
            Interleave(rgbRow, alphaRow, target.Slice(y * targetStride, targetStride), width);
        }
    }

    private static void GreyRow(ReadOnlySpan<byte> source, int bpc, ReadOnlySpan<byte> levels, Span<byte> target, int width)
    {
        if (bpc == 8)
        {
            source[..width].CopyTo(target);
            return;
        }

        for (int x = 0; x < width; x++)
            target[x] = levels[Sample(source, x, bpc)];
    }

    private static void ColourRow(ReadOnlySpan<byte> source, ColourModel colour, int bpc, ReadOnlySpan<byte> levels,
        ReadOnlySpan<byte> palette, Span<byte> rgb, int width)
    {
        switch (colour)
        {
            case ColourModel.Rgb:
                source[..(width * 3)].CopyTo(rgb);
                break;

            case ColourModel.Grey:
                for (int x = 0, o = 0; x < width; x++, o += 3)
                {
                    byte g = bpc == 8 ? source[x] : levels[Sample(source, x, bpc)];
                    rgb[o] = g;
                    rgb[o + 1] = g;
                    rgb[o + 2] = g;
                }
                break;

            case ColourModel.Indexed:
                for (int x = 0, o = 0; x < width; x++, o += 3)
                {
                    int p = 3 * (bpc == 8 ? source[x] : Sample(source, x, bpc));
                    rgb[o] = palette[p];
                    rgb[o + 1] = palette[p + 1];
                    rgb[o + 2] = palette[p + 2];
                }
                break;

            default:
                for (int x = 0, i = 0, o = 0; x < width; x++, i += 4, o += 3)
                {
                    int k = source[i + 3];
                    rgb[o] = (byte)(255 - Math.Min(255, source[i] + k));
                    rgb[o + 1] = (byte)(255 - Math.Min(255, source[i + 1] + k));
                    rgb[o + 2] = (byte)(255 - Math.Min(255, source[i + 2] + k));
                }
                break;
        }
    }

    /// <summary>A pixel is transparent when each of its samples lies within its key range.</summary>
    private static Span<byte> KeyRow(ReadOnlySpan<byte> source, int bpc, int components, ReadOnlySpan<int> key, Span<byte> alpha, int width)
    {
        for (int x = 0, i = 0; x < width; x++)
        {
            bool inside = true;
            for (int c = 0; c < components; c++, i++)
            {
                int s = bpc == 8 ? source[i] : Sample(source, i, bpc);
                inside &= s >= key[2 * c] && s <= key[2 * c + 1];
            }

            alpha[x] = inside ? (byte)0 : (byte)255;
        }

        return alpha;
    }

    private static void Interleave(ReadOnlySpan<byte> rgb, ReadOnlySpan<byte> alpha, Span<byte> rgba, int width)
    {
        for (int x = 0, i = 0, o = 0; x < width; x++, i += 3, o += 4)
        {
            rgba[o] = rgb[i];
            rgba[o + 1] = rgb[i + 1];
            rgba[o + 2] = rgb[i + 2];
            rgba[o + 3] = alpha[x];
        }
    }

    /// <summary>Sample <paramref name="index"/> of a packed row of fewer than 8 bits per sample, most significant bits first.</summary>
    private static int Sample(ReadOnlySpan<byte> row, int index, int bpc)
    {
        int bit = index * bpc;
        return (row[bit >> 3] >> (8 - bpc - (bit & 7))) & ((1 << bpc) - 1);
    }

    /// <summary>Converts between working layouts; see <see cref="PixelImage.ConvertTo"/>.</summary>
    public static PixelImage Convert(PixelImage image, PixelLayout layout, RgbColour background)
    {
        var result = PixelImage.CreateUninitialised(image.Width, image.Height, layout, image.Orientation);
        var s = image.Span;
        var d = result.Span;
        int n = image.Width * image.Height;
        int br = background.R, bg = background.G, bb = background.B;

        switch (image.Layout, layout)
        {
            case (PixelLayout.Grey8, PixelLayout.Rgb8):
                for (int i = 0, o = 0; i < n; i++, o += 3)
                    d[o] = d[o + 1] = d[o + 2] = s[i];
                break;

            case (PixelLayout.Grey8, PixelLayout.Rgba8):
                for (int i = 0, o = 0; i < n; i++, o += 4)
                {
                    d[o] = d[o + 1] = d[o + 2] = s[i];
                    d[o + 3] = 255;
                }
                break;

            case (PixelLayout.Rgb8, PixelLayout.Grey8):
                for (int i = 0, p = 0; i < n; i++, p += 3)
                    d[i] = Luma(s[p], s[p + 1], s[p + 2]);
                break;

            case (PixelLayout.Rgb8, PixelLayout.Rgba8):
                for (int i = 0, p = 0, o = 0; i < n; i++, p += 3, o += 4)
                {
                    d[o] = s[p];
                    d[o + 1] = s[p + 1];
                    d[o + 2] = s[p + 2];
                    d[o + 3] = 255;
                }
                break;

            case (PixelLayout.Rgba8, PixelLayout.Rgb8):
                for (int i = 0, p = 0, o = 0; i < n; i++, p += 4, o += 3)
                {
                    int a = s[p + 3];
                    d[o] = Over(s[p], br, a);
                    d[o + 1] = Over(s[p + 1], bg, a);
                    d[o + 2] = Over(s[p + 2], bb, a);
                }
                break;

            case (PixelLayout.Rgba8, PixelLayout.Grey8):
                for (int i = 0, p = 0; i < n; i++, p += 4)
                {
                    int a = s[p + 3];
                    d[i] = Luma(Over(s[p], br, a), Over(s[p + 1], bg, a), Over(s[p + 2], bb, a));
                }
                break;

            default:
                s.CopyTo(d);
                break;
        }

        return result;
    }

    /// <summary>ITU-R BT.601 luma in 16-bit fixed point, rounded: the weights and rounding Pillow's "L" conversion uses.</summary>
    internal static byte Luma(int r, int g, int b) => (byte)((r * 19595 + g * 38470 + b * 7471 + 0x8000) >> 16);

    /// <summary>A sample at straight alpha <paramref name="a"/> over an opaque background sample, rounded to nearest.</summary>
    internal static byte Over(int sample, int background, int a) => (byte)((sample * a + background * (255 - a) + 127) / 255);
}
