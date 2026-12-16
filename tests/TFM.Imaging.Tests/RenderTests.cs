namespace TFM.Imaging.Tests;

/// <summary>ImageRenderer end to end: orientation, reduced decoding, fits, flattening, errors.</summary>
public class RenderTests
{
    private static readonly RenderOptions Png = new() { Format = ImageFormat.Png };

    [Fact]
    public void Render_TurnsAnOrientedImageUpright_MatchingPillow()
    {
        var bytes = Fixtures.Load("orientation", "orientation6.png");
        var expect = Fixtures.Manifest("orientation")["orientation6.png"];

        var rendered = ImageRenderer.Render(bytes, Png);

        Assert.Equal((expect.GetProperty("uprightWidth").GetInt32(), expect.GetProperty("uprightHeight").GetInt32()), (rendered.Width, rendered.Height));
        using var decoded = ImageDecoder.DecodePixels(rendered.Bytes);
        Assert.Equal(ImageOrientation.TopLeft, decoded.Orientation);
        Assert.Equal(expect.GetProperty("uprightRgbaSha256").GetString(), Canonical.Sha256(Canonical.ToRgba(decoded)));
    }

    [Fact]
    public void Render_BoxAppliesToTheUprightImage()
    {
        // Stored 5 x 3, upright 3 x 5 (orientation 6). A 3 x 5 box fits it exactly; a 5 x 3 box
        // (the stored shape) would shrink it.
        var bytes = Fixtures.Load("orientation", "orientation6.jpg");

        var fits = ImageRenderer.Render(bytes, Png with { Resize = new ResizeOptions { Width = 3, Height = 5 } });
        var cropped = ImageRenderer.Render(bytes, Png with { Resize = new ResizeOptions { Width = 2, Height = 2, Fit = FitMode.Crop } });
        var padded = ImageRenderer.Render(bytes, Png with { Resize = new ResizeOptions { Width = 6, Height = 4, Fit = FitMode.Pad } });

        Assert.Equal((3, 5), (fits.Width, fits.Height));
        Assert.Equal((2, 2), (cropped.Width, cropped.Height));
        Assert.Equal((6, 4), (padded.Width, padded.Height));
        using (var image = ImageDecoder.DecodePixels(padded.Bytes))
            Assert.Equal((6, 4), (image.Width, image.Height));
    }

    [Fact]
    public void Render_JpegWithoutResize_EqualsDecodeThenOrient()
    {
        var bytes = Fixtures.Load("orientation", "orientation6.jpg");

        var rendered = ImageRenderer.Render(bytes, Png);

        using var decoded = ImageDecoder.DecodePixels(bytes);
        using var upright = decoded.Orient();
        using var output = ImageDecoder.DecodePixels(rendered.Bytes);
        Assert.True(upright.Pixels.Span.SequenceEqual(output.Pixels.Span));
    }

    [Fact]
    public void Render_LargeJpeg_DecodesReducedAndStaysCloseToTheFullSizePath()
    {
        // 1600 x 1200 to fit 400: decoded at 1/4 (400 x 300) instead of in full.
        using var source = Gradient(1600, 1200);
        var jpeg = ImageEncoder.EncodeJpeg(source, new JpegEncodeOptions { Quality = 92 });
        var box = new ResizeOptions { Width = 400, Height = 400 };

        var rendered = ImageRenderer.Render(jpeg, Png with { Resize = box });

        Assert.Equal((400, 300), (rendered.Width, rendered.Height));
        using var full = ImageDecoder.DecodePixels(jpeg);
        using var reference = full.Resize(box);
        using var output = ImageDecoder.DecodePixels(rendered.Bytes);
        Assert.Equal((reference.Width, reference.Height), (output.Width, output.Height));
        double psnr = Psnr(reference.Pixels.Span, output.Pixels.Span);
        Assert.True(psnr >= 40, $"PSNR {psnr:F1} dB against the full-size path.");
    }

    [Fact]
    public void Render_NeverEnlargesUnlessAsked()
    {
        var bytes = Fixtures.Load("orientation", "orientation1.png");

        var same = ImageRenderer.Render(bytes, Png with { Resize = new ResizeOptions { Width = 400, Height = 400 } });
        var larger = ImageRenderer.Render(bytes, Png with { Resize = new ResizeOptions { Width = 50, Height = 50, AllowUpscale = true } });

        Assert.Equal((5, 3), (same.Width, same.Height));
        Assert.Equal((50, 30), (larger.Width, larger.Height));
    }

    [Fact]
    public void Render_TransparencyToJpeg_IsFlattenedOntoTheBackground()
    {
        using var image = new PixelImage(16, 16, PixelLayout.Rgba8);
        var png = ImageEncoder.EncodePng(image);

        var black = ImageRenderer.Render(png, new RenderOptions { Background = RgbColour.Black });
        var white = ImageRenderer.Render(png, new RenderOptions());

        using var onBlack = ImageDecoder.DecodePixels(black.Bytes);
        using var onWhite = ImageDecoder.DecodePixels(white.Bytes);
        Assert.Equal(ImageFormat.Jpeg, ImageDecoder.DetectFormat(black.Bytes));
        Assert.All(onBlack.Pixels.ToArray(), b => Assert.InRange(b, 0, 3));
        Assert.All(onWhite.Pixels.ToArray(), b => Assert.InRange(b, 252, 255));
    }

    [Fact]
    public void Render_KeepsAlphaInPng()
    {
        var bytes = Fixtures.Load("resize", "source_rgba_64x48.png");

        var rendered = ImageRenderer.Render(bytes, Png with { Resize = new ResizeOptions { Width = 32 } });

        using var decoded = ImageDecoder.DecodePixels(rendered.Bytes);
        Assert.Equal(PixelLayout.Rgba8, decoded.Layout);
        Assert.Equal((32, 24), (decoded.Width, decoded.Height));
    }

    [Fact]
    public void Render_WebPHigherEffort_ReachesTheEncoder()
    {
        var bytes = Fixtures.Load("resize", "source_rgb_64x48.png");
        var options = new RenderOptions { Format = ImageFormat.WebP, Quality = 75 };
        using var pixels = ImageDecoder.DecodePixels(bytes);

        var lower = ImageRenderer.Render(bytes, options);
        var higher = ImageRenderer.Render(bytes, options with { WebPHigherEffort = true });

        Assert.False(options.WebPHigherEffort);
        Assert.Equal(ImageEncoder.EncodeWebP(pixels, new WebPEncodeOptions { Quality = 75 }), lower.Bytes);
        Assert.Equal(ImageEncoder.EncodeWebP(pixels, new WebPEncodeOptions { Quality = 75, HigherEffort = true }), higher.Bytes);
        Assert.NotEqual(lower.Bytes, higher.Bytes);
    }

    [Theory]
    [InlineData(ImageFormat.Jpeg)]
    [InlineData(ImageFormat.Png)]
    public void Render_WebPHigherEffort_IsIgnoredByOtherFormats(ImageFormat format)
    {
        var bytes = Fixtures.Load("resize", "source_rgb_64x48.png");
        var options = new RenderOptions { Format = format, Quality = 75 };

        Assert.Equal(ImageRenderer.Render(bytes, options).Bytes, ImageRenderer.Render(bytes, options with { WebPHigherEffort = true }).Bytes);
    }

    [Fact]
    public void Render_ToWebP_KeepsAlpha()
    {
        var bytes = Fixtures.Load("resize", "source_rgba_64x48.png");

        var rendered = ImageRenderer.Render(bytes, new RenderOptions { Format = ImageFormat.WebP, Quality = 75, Resize = new ResizeOptions { Width = 32 } });

        Assert.Equal(ImageFormat.WebP, ImageDecoder.DetectFormat(rendered.Bytes));
        using var decoded = ImageDecoder.DecodePixels(rendered.Bytes);
        Assert.Equal(PixelLayout.Rgba8, decoded.Layout);
        Assert.Equal((32, 24), (decoded.Width, decoded.Height));
    }

    [Fact]
    public void Render_Failures()
    {
        var bytes = Fixtures.Load("orientation", "orientation1.png");

        Assert.Equal(ImagingErrorKind.Corrupt, Assert.Throws<ImagingException>(() => ImageRenderer.Render(bytes.AsMemory(0, 40), Png)).Kind);
        Assert.Equal(ImagingErrorKind.Unsupported, Assert.Throws<ImagingException>(() => ImageRenderer.Render(new byte[10], Png)).Kind);
        Assert.Equal(ImagingErrorKind.Unsupported, Assert.Throws<ImagingException>(() => ImageRenderer.Render(bytes, Png with { Format = ImageFormat.Gif })).Kind);
        Assert.Equal(ImagingErrorKind.LimitExceeded, Assert.Throws<ImagingException>(() =>
            ImageRenderer.Render(bytes, Png with { Decode = new ImageDecodeOptions { MaxPixels = 14 } })).Kind);
        Assert.Throws<ArgumentOutOfRangeException>(() => ImageRenderer.Render(bytes, Png with { Quality = 0 }));
        Assert.Throws<ArgumentException>(() => ImageRenderer.Render(bytes, Png with { Resize = new ResizeOptions() }));
        Assert.Throws<ArgumentNullException>(() => ImageRenderer.Render(bytes, null!));
    }

    private static PixelImage Gradient(int width, int height)
    {
        var image = new PixelImage(width, height, PixelLayout.Rgb8);
        var p = image.Pixels.Span;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 3;
                p[o] = (byte)(x * 255 / width);
                p[o + 1] = (byte)(y * 255 / height);
                p[o + 2] = (byte)((x + y) * 255 / (width + height));
            }
        }

        return image;
    }

    private static double Psnr(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        double sum = 0;
        for (int i = 0; i < a.Length; i++)
            sum += (a[i] - b[i]) * (a[i] - b[i]);
        double mse = sum / a.Length;
        return mse == 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mse);
    }
}
