namespace TFM.Imaging.Tests;

/// <summary>
/// Resizing: the resampler against Pillow's Image.resize (generate_resize.py), within 1 per sample
/// (2 with alpha, for premultiplication rounding); fit geometry by hand; and aliasing.
/// </summary>
public class ResizeTests
{
    private const string Folder = "resize";

    public static TheoryData<string> Results()
    {
        var data = new TheoryData<string>();
        foreach (var (file, entry) in Fixtures.Manifest(Folder))
        {
            if (entry.TryGetProperty("source", out _))
                data.Add(file);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Results))]
    public void Resize_MatchesPillow(string file)
    {
        var expect = Fixtures.Manifest(Folder)[file];
        var filter = expect.GetProperty("filter").GetString() switch
        {
            "box" => ResizeFilter.Box,
            "bilinear" => ResizeFilter.Bilinear,
            "bicubic" => ResizeFilter.Bicubic,
            _ => ResizeFilter.Lanczos3
        };
        int width = expect.GetProperty("width").GetInt32(), height = expect.GetProperty("height").GetInt32();

        using var source = ImageDecoder.DecodePixels(Fixtures.Load(Folder, expect.GetProperty("source").GetString()!));
        using var reference = ImageDecoder.DecodePixels(Fixtures.Load(Folder, file));
        using var resized = source.Resize(new ResizeOptions { Width = width, Height = height, Fit = FitMode.Exact, Filter = filter });

        Assert.Equal((width, height), (resized.Width, resized.Height));
        Assert.Equal(source.Layout, resized.Layout);
        Assert.Equal(reference.Layout, resized.Layout);

        int tolerance = resized.HasAlpha ? 2 : 1;
        var actual = resized.Pixels.Span;
        var wanted = reference.Pixels.Span;
        int worst = 0, at = -1;
        for (int i = 0; i < actual.Length; i++)
        {
            // A fully transparent pixel's colour is not defined after premultiplication.
            if (resized.HasAlpha && (i & 3) != 3 && wanted[(i & ~3) + 3] == 0 && actual[(i & ~3) + 3] == 0)
                continue;
            int diff = Math.Abs(actual[i] - wanted[i]);
            if (diff > worst)
            {
                worst = diff;
                at = i;
            }
        }

        Assert.True(worst <= tolerance, $"Largest difference {worst} at sample {at} (expected {(at >= 0 ? wanted[at] : 0)}, got {(at >= 0 ? actual[at] : 0)}).");
    }

    [Theory]
    [InlineData(1000, 500, 400, 400, 400, 200)]
    [InlineData(500, 1000, 400, 400, 200, 400)]
    [InlineData(10000, 10, 400, 400, 400, 1)]
    [InlineData(10, 10000, 400, 400, 1, 400)]
    [InlineData(300, 200, 400, 400, 300, 200)]
    [InlineData(1000, 750, 400, 0, 400, 300)]
    [InlineData(1000, 750, 0, 300, 400, 300)]
    [InlineData(3, 3, 2, 2, 2, 2)]
    [InlineData(5, 3, 2, 2, 2, 1)]
    public void Max_FitsInsideTheBox_NeverEnlarging(int w, int h, int boxW, int boxH, int outW, int outH)
    {
        using var image = new PixelImage(w, h, PixelLayout.Grey8);

        using var resized = image.Resize(new ResizeOptions { Width = boxW, Height = boxH });

        Assert.Equal((outW, outH), (resized.Width, resized.Height));
    }

    [Fact]
    public void Max_WithAllowUpscale_Enlarges()
    {
        using var image = new PixelImage(300, 200, PixelLayout.Rgb8);

        using var resized = image.Resize(new ResizeOptions { Width = 400, Height = 400, AllowUpscale = true });
        using var tall = image.Resize(new ResizeOptions { Height = 1000, AllowUpscale = true });

        Assert.Equal((400, 267), (resized.Width, resized.Height));
        Assert.Equal((1500, 1000), (tall.Width, tall.Height));
    }

    [Fact]
    public void Max_RoundsHalvesToEven_AsSizingCodeUsingMathRoundDoes()
    {
        // 5 x 3 to fit 2 wide: 3 * 0.4 = 1.2 -> 1. 7 x 5 to fit 2 wide: 5 * 2/7 = 1.43 -> 1.
        // 10 x 5 into 3: 5 * 0.3 = 1.5 -> 2 (even).
        using var image = new PixelImage(10, 5, PixelLayout.Grey8);

        using var resized = image.Resize(new ResizeOptions { Width = 3 });

        Assert.Equal((3, 2), (resized.Width, resized.Height));
    }

    [Fact]
    public void Exact_Stretches()
    {
        using var image = new PixelImage(100, 50, PixelLayout.Rgba8);

        using var resized = image.Resize(new ResizeOptions { Width = 20, Height = 30, Fit = FitMode.Exact });

        Assert.Equal((20, 30), (resized.Width, resized.Height));
        Assert.Equal(PixelLayout.Rgba8, resized.Layout);
    }

    [Fact]
    public void Crop_CoversTheBoxAndTrimsBothSidesEqually()
    {
        // 8 x 2 grey: left half 0, right half 200, with a 100 column in the middle two. Cropped to
        // 2 x 2 (same height, no scaling), only the middle columns remain.
        using var image = new PixelImage(8, 2, PixelLayout.Grey8);
        byte[] row = [0, 0, 0, 100, 100, 200, 200, 200];
        row.CopyTo(image.Pixels.Span);
        row.CopyTo(image.Pixels.Span[8..]);

        using var cropped = image.Resize(new ResizeOptions { Width = 2, Height = 2, Fit = FitMode.Crop, Filter = ResizeFilter.Box });

        Assert.Equal([100, 100, 100, 100], cropped.Pixels.ToArray());
    }

    [Fact]
    public void Crop_EnlargesASmallImageToFillTheBox()
    {
        using var image = new PixelImage(10, 10, PixelLayout.Rgb8);

        using var cropped = image.Resize(new ResizeOptions { Width = 40, Height = 20, Fit = FitMode.Crop });

        Assert.Equal((40, 20), (cropped.Width, cropped.Height));
    }

    [Fact]
    public void Pad_CentresTheImageOnTheBackground()
    {
        // 4 x 2 grey 50 into 4 x 4 on white: rows 0 and 3 white, 1 and 2 the image.
        using var image = new PixelImage(4, 2, PixelLayout.Grey8);
        image.Pixels.Span.Fill(50);

        using var padded = image.Resize(new ResizeOptions { Width = 4, Height = 4, Fit = FitMode.Pad, Background = RgbColour.White });

        Assert.Equal(PixelLayout.Grey8, padded.Layout);
        Assert.Equal([255, 255, 255, 255, 50, 50, 50, 50, 50, 50, 50, 50, 255, 255, 255, 255], padded.Pixels.ToArray());
    }

    [Fact]
    public void Pad_WithoutABackground_IsTransparent()
    {
        using var image = new PixelImage(2, 4, PixelLayout.Rgb8);
        image.Pixels.Span.Fill(9);

        using var padded = image.Resize(new ResizeOptions { Width = 4, Height = 4, Fit = FitMode.Pad });

        Assert.Equal(PixelLayout.Rgba8, padded.Layout);
        var p = padded.Pixels.Span;
        Assert.Equal([0, 0, 0, 0], p[..4].ToArray());                    // (0, 0): outside
        Assert.Equal([9, 9, 9, 255], p.Slice(4 * 1, 4).ToArray());       // (1, 0): image
        Assert.Equal([9, 9, 9, 255], p.Slice(4 * 2, 4).ToArray());       // (2, 0): image
        Assert.Equal([0, 0, 0, 0], p.Slice(4 * 3, 4).ToArray());         // (3, 0): outside
    }

    [Fact]
    public void Pad_ColourBackgroundOnGrey_GivesRgb()
    {
        using var image = new PixelImage(4, 2, PixelLayout.Grey8);

        using var padded = image.Resize(new ResizeOptions { Width = 4, Height = 4, Fit = FitMode.Pad, Background = new RgbColour(10, 20, 30) });

        Assert.Equal(PixelLayout.Rgb8, padded.Layout);
        Assert.Equal([10, 20, 30], padded.Pixels[..3].ToArray());
    }

    [Fact]
    public void Checkerboard_ReducedEightTimes_IsUniformGrey()
    {
        // Plain bilinear sampling of a 1-pixel checkerboard picks single pixels and comes out black
        // or white; a filter widened with the reduction averages them to grey.
        using var image = new PixelImage(64, 64, PixelLayout.Grey8);
        var p = image.Pixels.Span;
        for (int y = 0; y < 64; y++)
        {
            for (int x = 0; x < 64; x++)
                p[y * 64 + x] = (byte)((x + y) % 2 == 0 ? 0 : 255);
        }

        foreach (var filter in new[] { ResizeFilter.Box, ResizeFilter.Bilinear, ResizeFilter.Bicubic, ResizeFilter.Lanczos3 })
        {
            using var small = image.Resize(new ResizeOptions { Width = 8, Height = 8, Fit = FitMode.Exact, Filter = filter });
            foreach (byte value in small.Pixels.Span)
                Assert.InRange(value, 125, 130);
        }
    }

    [Fact]
    public void SameSize_IsACopy()
    {
        using var image = new PixelImage(3, 2, PixelLayout.Rgb8, ImageOrientation.RightTop);
        image.Pixels.Span[0] = 77;

        using var same = image.Resize(new ResizeOptions { Width = 3, Height = 2, Fit = FitMode.Exact });
        same.Pixels.Span[1] = 1;

        Assert.Equal(77, same.Pixels.Span[0]);
        Assert.Equal(0, image.Pixels.Span[1]);
        Assert.Equal(ImageOrientation.RightTop, same.Orientation);
    }

    [Fact]
    public void Options_AreValidated()
    {
        using var image = new PixelImage(3, 2, PixelLayout.Rgb8);

        Assert.Throws<ArgumentException>(() => image.Resize(new ResizeOptions()));
        Assert.Throws<ArgumentException>(() => image.Resize(new ResizeOptions { Width = 5, Fit = FitMode.Crop }));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Resize(new ResizeOptions { Width = -1, Height = 5 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Resize(new ResizeOptions { Width = 5, Filter = (ResizeFilter)9 }));
        Assert.Throws<ArgumentNullException>(() => image.Resize(null!));
    }
}
