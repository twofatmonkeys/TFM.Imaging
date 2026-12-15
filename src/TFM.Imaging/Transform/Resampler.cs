using System.Buffers;

namespace TFM.Imaging.Transform;

/// <summary>
/// Resizing. The resampling follows Pillow's Resample.c (the separable convolution behind
/// <c>Image.resize</c>): a filter whose support widens with the reduction, so every source pixel
/// counts towards some output pixel; coefficients normalised to sum to one and held in 22-bit
/// fixed point; a horizontal pass over only the rows the vertical pass reads, then the vertical
/// pass. Alpha is premultiplied for the filter and divided out after, as Pillow does for RGBA.
/// Resampling is in encoded sRGB, not linear light, as in Pillow and SkiaSharp.
/// </summary>
internal static class Resampler
{
    private const int PrecisionBits = 32 - 8 - 2;

    public static PixelImage Apply(PixelImage image, ResizeOptions options)
    {
        int w = image.Width, h = image.Height;
        switch (options.Fit)
        {
            case FitMode.Exact:
                return Resize(image, options.Width, options.Height, 0, 0, w, h, options.Filter);

            case FitMode.Max:
            {
                var (width, height) = ResampledSize(w, h, options);
                if (width == w && height == h)
                    return image.ConvertTo(image.Layout);
                return Resize(image, width, height, 0, 0, w, h, options.Filter);
            }

            case FitMode.Crop:
            {
                // The source rectangle with the box's aspect ratio, centred, at sub-pixel precision.
                double scale = Math.Max((double)options.Width / w, (double)options.Height / h);
                double cropWidth = options.Width / scale, cropHeight = options.Height / scale;
                double x0 = (w - cropWidth) / 2, y0 = (h - cropHeight) / 2;
                return Resize(image, options.Width, options.Height, x0, y0, x0 + cropWidth, y0 + cropHeight, options.Filter);
            }

            default:
                return Pad(image, options);
        }
    }

    /// <summary>
    /// The size a fit resamples the whole image to, before any crop or padding: the box for
    /// Exact, the fitted size for Max (the image's own when it must not enlarge), the covering
    /// size for Crop, the inner size for Pad.
    /// </summary>
    internal static (int Width, int Height) ResampledSize(int w, int h, ResizeOptions options)
    {
        switch (options.Fit)
        {
            case FitMode.Exact:
                return (options.Width, options.Height);
            case FitMode.Max:
            {
                double boxWidth = options.Width > 0 ? options.Width : double.PositiveInfinity;
                double boxHeight = options.Height > 0 ? options.Height : double.PositiveInfinity;
                double scale = Math.Min(boxWidth / w, boxHeight / h);
                return scale >= 1 && !options.AllowUpscale ? (w, h) : Scaled(w, h, scale);
            }
            case FitMode.Crop:
                return Scaled(w, h, Math.Max((double)options.Width / w, (double)options.Height / h));
            default:
                return Scaled(w, h, Math.Min((double)options.Width / w, (double)options.Height / h));
        }
    }

    /// <summary>A size scaled and rounded to the nearest pixel (ties to even, as <see cref="Math.Round(double)"/>), at least 1.</summary>
    private static (int Width, int Height) Scaled(int w, int h, double scale) =>
        (Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale)));

    private static PixelImage Pad(PixelImage image, ResizeOptions options)
    {
        int boxWidth = options.Width, boxHeight = options.Height;
        var (width, height) = ResampledSize(image.Width, image.Height, options);
        width = Math.Min(width, boxWidth);
        height = Math.Min(height, boxHeight);

        var background = options.Background;
        var layout = background is not { } bg ? PixelLayout.Rgba8
            : image.Layout == PixelLayout.Rgba8 ? PixelLayout.Rgba8
            : image.Layout == PixelLayout.Grey8 && bg.R == bg.G && bg.G == bg.B ? PixelLayout.Grey8
            : PixelLayout.Rgb8;

        using var resized = Resize(image, width, height, 0, 0, image.Width, image.Height, options.Filter);
        using var converted = resized.Layout == layout ? null : resized.ConvertTo(layout);
        var inner = converted ?? resized;

        var canvas = PixelImage.CreateUninitialised(boxWidth, boxHeight, layout, image.Orientation);
        var target = canvas.Span;
        if (background is { } colour)
        {
            Span<byte> pixel = [colour.R, colour.G, colour.B, 255];
            if (layout == PixelLayout.Grey8)
                target.Fill(colour.R);
            else
                Fill(target, pixel[..canvas.BytesPerPixel]);
        }
        else
        {
            target.Clear();
        }

        int left = (boxWidth - width) / 2, top = (boxHeight - height) / 2;
        int bpp = canvas.BytesPerPixel, rowBytes = width * bpp;
        var source = inner.Span;
        for (int y = 0; y < height; y++)
            source.Slice(y * rowBytes, rowBytes).CopyTo(target.Slice((top + y) * canvas.Stride + left * bpp, rowBytes));
        return canvas;
    }

    private static void Fill(Span<byte> target, ReadOnlySpan<byte> pixel)
    {
        for (int i = 0; i < target.Length; i += pixel.Length)
            pixel.CopyTo(target[i..]);
    }

    /// <summary>
    /// Resamples the source rectangle (<paramref name="x0"/>, <paramref name="y0"/>) to
    /// (<paramref name="x1"/>, <paramref name="y1"/>), in source pixels and possibly fractional,
    /// to <paramref name="width"/> by <paramref name="height"/>.
    /// </summary>
    private static PixelImage Resize(PixelImage image, int width, int height, double x0, double y0, double x1, double y1, ResizeFilter filter)
    {
        if (filter == ResizeFilter.Auto)
            filter = width < x1 - x0 || height < y1 - y0 ? ResizeFilter.Bicubic : ResizeFilter.Bilinear;

        bool alpha = image.Layout == PixelLayout.Rgba8;
        using var premultiplied = alpha ? Premultiply(image) : null;
        var input = premultiplied ?? image;

        var result = Resample(input, width, height, x0, y0, x1, y1, filter);
        if (alpha)
            Unpremultiply(result.Span);
        return result;
    }

    private static PixelImage Resample(PixelImage input, int width, int height, double x0, double y0, double x1, double y1, ResizeFilter filter)
    {
        int bpp = input.BytesPerPixel;
        bool horizontal = width != input.Width || x0 != 0 || x1 != input.Width;
        bool vertical = height != input.Height || y0 != 0 || y1 != input.Height;

        var (xBounds, xKernel, xSize) = Coefficients(input.Width, x0, x1, width, filter);
        var (yBounds, yKernel, ySize) = Coefficients(input.Height, y0, y1, height, filter);
        try
        {
            int firstRow = yBounds[0];
            int lastRow = yBounds[2 * height - 2] + yBounds[2 * height - 1];

            PixelImage? middle = null;
            try
            {
                var rows = input;
                if (horizontal)
                {
                    for (int i = 0; i < height; i++)
                        yBounds[2 * i] -= firstRow;
                    middle = PixelImage.CreateUninitialised(width, lastRow - firstRow, input.Layout, input.Orientation);
                    Horizontal(input.Span, input.Stride, firstRow, middle.Span, middle.Stride, middle.Height, width, bpp, xBounds, xKernel, xSize);
                    rows = middle;
                }

                if (!vertical)
                {
                    if (middle is null)
                        return rows.ConvertTo(rows.Layout);
                    var done = middle;
                    middle = null;
                    return done;
                }

                var output = PixelImage.CreateUninitialised(width, height, input.Layout, input.Orientation);
                Vertical(rows.Span, rows.Stride, output.Span, output.Stride, width * bpp, height, yBounds, yKernel, ySize);
                return output;
            }
            finally
            {
                middle?.Dispose();
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(xBounds);
            ArrayPool<int>.Shared.Return(xKernel);
            ArrayPool<int>.Shared.Return(yBounds);
            ArrayPool<int>.Shared.Return(yKernel);
        }
    }

    /// <summary>
    /// Pillow's precompute_coeffs and normalize_coeffs_8bpc: for each output position, the first
    /// source position and count it reads, and its weights in fixed point. Returns pooled arrays.
    /// </summary>
    private static (int[] Bounds, int[] Kernel, int KernelSize) Coefficients(int inSize, double in0, double in1, int outSize, ResizeFilter filter)
    {
        double support = Support(filter);
        double scale = (in1 - in0) / outSize;
        double filterScale = Math.Max(scale, 1.0);
        support *= filterScale;
        int kernelSize = (int)Math.Ceiling(support) * 2 + 1;

        var bounds = ArrayPool<int>.Shared.Rent(outSize * 2);
        var kernel = ArrayPool<int>.Shared.Rent(outSize * kernelSize);
        Span<double> weights = kernelSize <= 512 ? stackalloc double[kernelSize] : new double[kernelSize];
        double inverse = 1.0 / filterScale;

        for (int xx = 0; xx < outSize; xx++)
        {
            double center = in0 + (xx + 0.5) * scale;
            int xmin = (int)(center - support + 0.5);
            if (xmin < 0)
                xmin = 0;
            int xmax = (int)(center + support + 0.5);
            if (xmax > inSize)
                xmax = inSize;
            xmax -= xmin;

            double total = 0;
            for (int x = 0; x < xmax; x++)
            {
                double weight = Filter(filter, (x + xmin - center + 0.5) * inverse);
                weights[x] = weight;
                total += weight;
            }

            var k = kernel.AsSpan(xx * kernelSize, kernelSize);
            for (int x = 0; x < kernelSize; x++)
            {
                double weight = x < xmax && total != 0 ? weights[x] / total : x < xmax ? weights[x] : 0;
                k[x] = weight < 0
                    ? (int)(-0.5 + weight * (1 << PrecisionBits))
                    : (int)(0.5 + weight * (1 << PrecisionBits));
            }

            bounds[2 * xx] = xmin;
            bounds[2 * xx + 1] = Math.Max(xmax, 0);
        }

        return (bounds, kernel, kernelSize);
    }

    private static double Support(ResizeFilter filter) => filter switch
    {
        ResizeFilter.Box => 0.5,
        ResizeFilter.Bilinear => 1.0,
        ResizeFilter.Bicubic => 2.0,
        _ => 3.0
    };

    /// <summary>Pillow's box, bilinear, bicubic (a = -0.5) and lanczos filters.</summary>
    private static double Filter(ResizeFilter filter, double x)
    {
        switch (filter)
        {
            case ResizeFilter.Box:
                return x > -0.5 && x <= 0.5 ? 1.0 : 0.0;
            case ResizeFilter.Bilinear:
                x = Math.Abs(x);
                return x < 1.0 ? 1.0 - x : 0.0;
            case ResizeFilter.Bicubic:
            {
                const double a = -0.5;
                x = Math.Abs(x);
                if (x < 1.0)
                    return ((a + 2.0) * x - (a + 3.0)) * x * x + 1;
                if (x < 2.0)
                    return (((x - 5) * x + 8) * x - 4) * a;
                return 0.0;
            }
            default:
                return x >= -3.0 && x < 3.0 ? Sinc(x) * Sinc(x / 3) : 0.0;
        }
    }

    private static double Sinc(double x)
    {
        if (x == 0.0)
            return 1.0;
        x *= Math.PI;
        return Math.Sin(x) / x;
    }

    private static byte Clip(int value) => (byte)Math.Clamp(value >> PrecisionBits, 0, 255);

    private static void Horizontal(ReadOnlySpan<byte> source, int sourceStride, int firstRow, Span<byte> target, int targetStride,
        int rows, int width, int bpp, int[] bounds, int[] kernel, int kernelSize)
    {
        const int half = 1 << (PrecisionBits - 1);
        for (int y = 0; y < rows; y++)
        {
            var input = source.Slice((y + firstRow) * sourceStride, sourceStride);
            var output = target.Slice(y * targetStride, targetStride);
            for (int xx = 0; xx < width; xx++)
            {
                int xmin = bounds[2 * xx], count = bounds[2 * xx + 1];
                var k = kernel.AsSpan(xx * kernelSize, count);
                var pixels = input.Slice(xmin * bpp, count * bpp);
                switch (bpp)
                {
                    case 1:
                    {
                        int s = half;
                        for (int x = 0; x < count; x++)
                            s += pixels[x] * k[x];
                        output[xx] = Clip(s);
                        break;
                    }
                    case 3:
                    {
                        int s0 = half, s1 = half, s2 = half;
                        for (int x = 0, p = 0; x < count; x++, p += 3)
                        {
                            int weight = k[x];
                            s0 += pixels[p] * weight;
                            s1 += pixels[p + 1] * weight;
                            s2 += pixels[p + 2] * weight;
                        }

                        output[3 * xx] = Clip(s0);
                        output[3 * xx + 1] = Clip(s1);
                        output[3 * xx + 2] = Clip(s2);
                        break;
                    }
                    default:
                    {
                        int s0 = half, s1 = half, s2 = half, s3 = half;
                        for (int x = 0, p = 0; x < count; x++, p += 4)
                        {
                            int weight = k[x];
                            s0 += pixels[p] * weight;
                            s1 += pixels[p + 1] * weight;
                            s2 += pixels[p + 2] * weight;
                            s3 += pixels[p + 3] * weight;
                        }

                        output[4 * xx] = Clip(s0);
                        output[4 * xx + 1] = Clip(s1);
                        output[4 * xx + 2] = Clip(s2);
                        output[4 * xx + 3] = Clip(s3);
                        break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// The vertical pass works on whole rows of samples, since every sample of a row has the same
    /// weights: each source row is added into an accumulator row in turn, so memory is read in
    /// order. Integer sums do not depend on the order, so this gives Pillow's result exactly.
    /// </summary>
    private static void Vertical(ReadOnlySpan<byte> source, int sourceStride, Span<byte> target, int targetStride, int rowBytes,
        int height, int[] bounds, int[] kernel, int kernelSize)
    {
        const int half = 1 << (PrecisionBits - 1);
        var rented = ArrayPool<int>.Shared.Rent(rowBytes);
        try
        {
            var sums = rented.AsSpan(0, rowBytes);
            for (int yy = 0; yy < height; yy++)
            {
                int ymin = bounds[2 * yy], count = bounds[2 * yy + 1];
                var k = kernel.AsSpan(yy * kernelSize, count);
                sums.Fill(half);
                for (int y = 0; y < count; y++)
                {
                    var row = source.Slice((ymin + y) * sourceStride, rowBytes);
                    int weight = k[y];
                    for (int i = 0; i < rowBytes; i++)
                        sums[i] += row[i] * weight;
                }

                var output = target.Slice(yy * targetStride, rowBytes);
                for (int i = 0; i < rowBytes; i++)
                    output[i] = Clip(sums[i]);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rented);
        }
    }

    /// <summary>Straight alpha to premultiplied, rounding as Pillow's MULDIV255 does.</summary>
    private static PixelImage Premultiply(PixelImage image)
    {
        var result = PixelImage.CreateUninitialised(image.Width, image.Height, PixelLayout.Rgba8, image.Orientation);
        var s = image.Span;
        var d = result.Span;
        for (int p = 0; p < s.Length; p += 4)
        {
            int a = s[p + 3];
            d[p] = MulDiv255(s[p], a);
            d[p + 1] = MulDiv255(s[p + 1], a);
            d[p + 2] = MulDiv255(s[p + 2], a);
            d[p + 3] = (byte)a;
        }

        return result;
    }

    private static byte MulDiv255(int a, int b)
    {
        int t = a * b + 128;
        return (byte)(((t >> 8) + t) >> 8);
    }

    /// <summary>Premultiplied back to straight alpha, as Pillow's rgbA2rgba does (truncating division).</summary>
    private static void Unpremultiply(Span<byte> pixels)
    {
        for (int p = 0; p < pixels.Length; p += 4)
        {
            int a = pixels[p + 3];
            if (a is 0 or 255)
                continue;
            pixels[p] = (byte)Math.Min(255, 255 * pixels[p] / a);
            pixels[p + 1] = (byte)Math.Min(255, 255 * pixels[p + 1] / a);
            pixels[p + 2] = (byte)Math.Min(255, 255 * pixels[p + 2] / a);
        }
    }
}
