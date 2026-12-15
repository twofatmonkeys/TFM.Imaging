namespace TFM.Imaging.Tests;

/// <summary>
/// Working pixels: construction, layout conversion, flattening and cropping by hand, and
/// <see cref="ImageDecoder.DecodePixels"/> on fixtures of each kind.
/// </summary>
public class PixelImageTests
{
    [Theory]
    [InlineData(PixelLayout.Grey8, 1)]
    [InlineData(PixelLayout.Rgb8, 3)]
    [InlineData(PixelLayout.Rgba8, 4)]
    public void New_IsZeroedAndPacked(PixelLayout layout, int bytesPerPixel)
    {
        using var image = new PixelImage(5, 3, layout);

        Assert.Equal(bytesPerPixel, image.BytesPerPixel);
        Assert.Equal(5 * bytesPerPixel, image.Stride);
        Assert.Equal(5 * 3 * bytesPerPixel, image.Pixels.Length);
        Assert.False(image.Pixels.Span.ContainsAnyExcept((byte)0));
        Assert.Equal(layout == PixelLayout.Rgba8, image.HasAlpha);
        Assert.Equal(ImageOrientation.TopLeft, image.Orientation);
    }

    [Fact]
    public void New_RejectsBadArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PixelImage(0, 1, PixelLayout.Grey8));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PixelImage(1, 0, PixelLayout.Grey8));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PixelImage(1, 1, (PixelLayout)7));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PixelImage(int.MaxValue, 2, PixelLayout.Grey8));
    }

    [Fact]
    public void Disposed_ThrowsOnUse()
    {
        var image = new PixelImage(2, 2, PixelLayout.Rgb8);
        image.Dispose();
        image.Dispose();

        Assert.Throws<ObjectDisposedException>(() => image.Pixels);
        Assert.Throws<ObjectDisposedException>(() => image.Orient());
        Assert.Throws<ObjectDisposedException>(() => image.ConvertTo(PixelLayout.Grey8));
        Assert.Throws<ObjectDisposedException>(() => image.Crop(0, 0, 1, 1));
    }

    [Fact]
    public void ConvertTo_GreyToColour_ReplicatesAndAddsOpaqueAlpha()
    {
        using var grey = Filled(2, 1, PixelLayout.Grey8, [7, 200]);

        using var rgb = grey.ConvertTo(PixelLayout.Rgb8);
        using var rgba = grey.ConvertTo(PixelLayout.Rgba8);

        Assert.Equal([7, 7, 7, 200, 200, 200], rgb.Pixels.ToArray());
        Assert.Equal([7, 7, 7, 255, 200, 200, 200, 255], rgba.Pixels.ToArray());
    }

    [Fact]
    public void ConvertTo_ColourToGrey_UsesBt601Weights()
    {
        // Worked by hand: (r*19595 + g*38470 + b*7471 + 32768) >> 16.
        using var rgb = Filled(4, 1, PixelLayout.Rgb8, [255, 0, 0, 0, 255, 0, 0, 0, 255, 100, 150, 200]);

        using var grey = rgb.ConvertTo(PixelLayout.Grey8);

        Assert.Equal([76, 150, 29, 141], grey.Pixels.ToArray());
    }

    [Fact]
    public void ConvertTo_RemovingAlpha_CompositesOntoWhiteByDefault()
    {
        // (sample * a + background * (255 - a) + 127) / 255 per sample.
        using var rgba = Filled(3, 1, PixelLayout.Rgba8, [10, 20, 30, 255, 10, 20, 30, 0, 200, 100, 0, 128]);

        using var onWhite = rgba.ConvertTo(PixelLayout.Rgb8);
        using var onBlack = rgba.Flatten(RgbColour.Black);
        using var onBlue = rgba.ConvertTo(PixelLayout.Rgb8, new RgbColour(0, 0, 255));

        Assert.Equal([10, 20, 30, 255, 255, 255, 227, 177, 127], onWhite.Pixels.ToArray());
        Assert.Equal([10, 20, 30, 0, 0, 0, 100, 50, 0], onBlack.Pixels.ToArray());
        Assert.Equal([10, 20, 30, 0, 0, 255, 100, 50, 127], onBlue.Pixels.ToArray());
    }

    [Fact]
    public void ConvertTo_RgbaToGrey_CompositesThenTakesLuma()
    {
        using var rgba = Filled(1, 1, PixelLayout.Rgba8, [200, 100, 0, 128]);

        using var grey = rgba.ConvertTo(PixelLayout.Grey8, RgbColour.Black);

        // Composited (100, 50, 0), then (100*19595 + 50*38470 + 32768) >> 16 = 59.
        Assert.Equal([59], grey.Pixels.ToArray());
    }

    [Fact]
    public void ConvertTo_SameLayout_Copies()
    {
        using var source = Filled(2, 1, PixelLayout.Rgb8, [1, 2, 3, 4, 5, 6], ImageOrientation.LeftBottom);

        using var copy = source.ConvertTo(PixelLayout.Rgb8);
        copy.Pixels.Span[0] = 99;

        Assert.Equal(1, source.Pixels.Span[0]);
        Assert.Equal(ImageOrientation.LeftBottom, copy.Orientation);
    }

    [Fact]
    public void Crop_CopiesTheRectangle()
    {
        using var image = Filled(4, 3, PixelLayout.Grey8, [0, 1, 2, 3, 10, 11, 12, 13, 20, 21, 22, 23], ImageOrientation.RightTop);

        using var crop = image.Crop(1, 1, 2, 2);

        Assert.Equal(2, crop.Width);
        Assert.Equal(2, crop.Height);
        Assert.Equal([11, 12, 21, 22], crop.Pixels.ToArray());
        Assert.Equal(ImageOrientation.RightTop, crop.Orientation);
    }

    [Fact]
    public void Crop_RejectsARectangleOutsideTheImage()
    {
        using var image = new PixelImage(4, 3, PixelLayout.Rgb8);

        Assert.Throws<ArgumentOutOfRangeException>(() => image.Crop(-1, 0, 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Crop(0, 0, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Crop(3, 0, 2, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Crop(0, 2, 1, 2));
        using var whole = image.Crop(0, 0, 4, 3);
        Assert.Equal(image.Pixels.Length, whole.Pixels.Length);
    }

    [Theory]
    [InlineData("png", "grey1_seq.png", PixelLayout.Grey8)]
    [InlineData("png", "filter_none_rgb8.png", PixelLayout.Rgb8)]
    [InlineData("png", "filter_none_rgba16.png", PixelLayout.Rgba8)]
    [InlineData("bmp", "header_only.bmp", PixelLayout.Rgba8)]
    [InlineData("ico", "rgb24_opaque.ico", PixelLayout.Rgb8)]
    public void DecodePixels_ChoosesTheLayout(string folder, string file, PixelLayout layout)
    {
        var bytes = Fixtures.Load(folder, file);

        using var pixels = ImageDecoder.DecodePixels(bytes);
        using var decoded = ImageDecoder.Decode(bytes, new ImageDecodeOptions { AllowEncoded = false });

        Assert.Equal(layout, pixels.Layout);
        Assert.Equal(decoded.Width, pixels.Width);
        Assert.Equal(decoded.Height, pixels.Height);
        Assert.Equal(Canonical.Sha256(Canonical.ToRgba(decoded)), Canonical.Sha256(Canonical.ToRgba(pixels)));
    }

    [Fact]
    public void DecodePixels_ColourKey_BecomesAlpha()
    {
        var manifest = Fixtures.Manifest("gif");
        string file = manifest.First(e => e.Value.GetProperty("outcome").GetString() == "decoded"
            && e.Value.TryGetProperty("colourKey", out var key) && key.ValueKind != JsonValueKind.Null).Key;

        using var pixels = ImageDecoder.DecodePixels(Fixtures.Load("gif", file));

        Assert.Equal(PixelLayout.Rgba8, pixels.Layout);
        Assert.Equal(manifest[file].GetProperty("rgbaSha256").GetString(), Canonical.Sha256(pixels.Pixels.Span));
    }

    [Fact]
    public void DecodePixels_Cmyk_IsConvertedNaively()
    {
        var bytes = Fixtures.Load("tiff", "pil_cmyk_lzw.tif");
        using var decoded = ImageDecoder.Decode(bytes, new ImageDecodeOptions { AllowEncoded = false });
        Assert.Equal(ColourModel.Cmyk, decoded.Colour);

        using var pixels = ImageDecoder.DecodePixels(bytes);

        Assert.Equal(PixelLayout.Rgb8, pixels.Layout);
        var cmyk = decoded.Pixels.Span;
        var rgb = pixels.Pixels.Span;
        for (int p = 0; p < decoded.Width * decoded.Height; p++)
        {
            int k = cmyk[4 * p + 3];
            for (int c = 0; c < 3; c++)
                Assert.Equal(255 - Math.Min(255, cmyk[4 * p + c] + k), rgb[3 * p + c]);
        }
    }

    [Fact]
    public void DecodePixels_Jpeg_IsNotYetSupported()
    {
        var bytes = Fixtures.Load("orientation", "orientation1.jpg");

        var error = Assert.Throws<ImagingException>(() => ImageDecoder.DecodePixels(bytes));

        Assert.Equal(ImagingErrorKind.Unsupported, error.Kind);
    }

    [Fact]
    public void DecodePixels_CountsTheWorkingPixelsAgainstTheLimit()
    {
        // 1-bit grey decodes small, but its working pixels take a byte each.
        var bytes = Fixtures.Load("png", "grey1_seq.png");
        var info = ImageDecoder.Identify(bytes);
        var options = new ImageDecodeOptions { MaxDecodedBytes = info.PixelCount - 1 };

        using (ImageDecoder.Decode(bytes, options with { AllowEncoded = false }))
        {
        }

        var error = Assert.Throws<ImagingException>(() => ImageDecoder.DecodePixels(bytes, options));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
    }

    [Fact]
    public void ToPixels_OnAnEncodedImage_Throws()
    {
        using var encoded = ImageDecoder.Decode(Fixtures.Load("orientation", "orientation1.jpg"));
        Assert.NotNull(encoded.Encoded);

        Assert.Throws<InvalidOperationException>(() => encoded.ToPixels());
    }

    [Fact]
    public void ToPixels_OnADisposedImage_Throws()
    {
        var decoded = ImageDecoder.Decode(Fixtures.Load("png", "filter_none_rgb8.png"), new ImageDecodeOptions { AllowEncoded = false });
        decoded.Dispose();

        Assert.Throws<ObjectDisposedException>(() => decoded.ToPixels());
    }

    [Theory]
    [InlineData(1, ImageOrientation.TopLeft)]
    [InlineData(6, ImageOrientation.RightTop)]
    [InlineData(8, ImageOrientation.LeftBottom)]
    [InlineData(0, ImageOrientation.TopLeft)]
    [InlineData(9, ImageOrientation.TopLeft)]
    [InlineData(65535, ImageOrientation.TopLeft)]
    public void ExifOrientation_OutsideOneToEight_IsTopLeft(int value, ImageOrientation expected)
    {
        // A little-endian TIFF block holding one IFD with Orientation (274), SHORT, count 1.
        byte[] block =
        [
            (byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0,
            1, 0,
            0x12, 0x01, 3, 0, 1, 0, 0, 0, (byte)value, (byte)(value >> 8), 0, 0,
            0, 0, 0, 0
        ];

        var exif = ExifReader.Read(block);

        Assert.NotNull(exif);
        Assert.Equal(expected, exif.Orientation);
    }

    private static PixelImage Filled(int width, int height, PixelLayout layout, byte[] samples,
        ImageOrientation orientation = ImageOrientation.TopLeft)
    {
        var image = new PixelImage(width, height, layout, orientation);
        samples.CopyTo(image.Pixels.Span);
        return image;
    }
}
