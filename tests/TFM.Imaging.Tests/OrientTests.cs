namespace TFM.Imaging.Tests;

/// <summary>
/// Orientation: the eight transforms by hand on a tiny image whose every pixel differs, and the
/// whole path (EXIF read, decode, orient) against Pillow on fixtures stored in each orientation.
/// </summary>
public class OrientTests
{
    // Stored 3 x 2, pixels named by value:
    //   1 2 3
    //   4 5 6
    // Each expected grid is the image shown upright, row by row (Pillow's transposes for EXIF 2 to 8).
    public static TheoryData<ImageOrientation, int, int, byte[]> Cases() => new()
    {
        { ImageOrientation.TopLeft, 3, 2, [1, 2, 3, 4, 5, 6] },
        { ImageOrientation.TopRight, 3, 2, [3, 2, 1, 6, 5, 4] },
        { ImageOrientation.BottomRight, 3, 2, [6, 5, 4, 3, 2, 1] },
        { ImageOrientation.BottomLeft, 3, 2, [4, 5, 6, 1, 2, 3] },
        { ImageOrientation.LeftTop, 2, 3, [1, 4, 2, 5, 3, 6] },
        { ImageOrientation.RightTop, 2, 3, [4, 1, 5, 2, 6, 3] },
        { ImageOrientation.RightBottom, 2, 3, [6, 3, 5, 2, 4, 1] },
        { ImageOrientation.LeftBottom, 2, 3, [3, 6, 2, 5, 1, 4] },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Orient_MovesEveryPixel_InEveryLayout(ImageOrientation orientation, int width, int height, byte[] expected)
    {
        foreach (var layout in Enum.GetValues<PixelLayout>())
        {
            using var stored = new PixelImage(3, 2, layout, orientation);
            int bpp = stored.BytesPerPixel;
            var pixels = stored.Pixels.Span;
            for (int p = 0; p < 6; p++)
            {
                // Each sample of a pixel differs too, so a pixel split across positions shows.
                for (int c = 0; c < bpp; c++)
                    pixels[p * bpp + c] = (byte)((p + 1) * 10 + c);
            }

            using var upright = stored.Orient();

            Assert.Equal(width, upright.Width);
            Assert.Equal(height, upright.Height);
            Assert.Equal(layout, upright.Layout);
            Assert.Equal(ImageOrientation.TopLeft, upright.Orientation);
            var result = upright.Pixels.Span;
            for (int p = 0; p < 6; p++)
            {
                for (int c = 0; c < bpp; c++)
                    Assert.Equal((byte)(expected[p] * 10 + c), result[p * bpp + c]);
            }
        }
    }

    [Fact]
    public void Orient_WithAnExplicitOrientation_IgnoresTheStoredOne()
    {
        using var stored = new PixelImage(3, 2, PixelLayout.Grey8, ImageOrientation.RightTop);
        "\u0001\u0002\u0003\u0004\u0005\u0006"u8.ToArray().CopyTo(stored.Pixels.Span);

        using var mirrored = stored.Orient(ImageOrientation.TopRight);

        Assert.Equal([3, 2, 1, 6, 5, 4], mirrored.Pixels.ToArray());
        Assert.Equal(ImageOrientation.TopLeft, mirrored.Orientation);
    }

    [Fact]
    public void Orient_LeavesTheSourceUnchanged()
    {
        using var stored = new PixelImage(3, 2, PixelLayout.Grey8, ImageOrientation.BottomRight);
        "\u0001\u0002\u0003\u0004\u0005\u0006"u8.ToArray().CopyTo(stored.Pixels.Span);

        using var upright = stored.Orient();

        Assert.Equal([1, 2, 3, 4, 5, 6], stored.Pixels.ToArray());
        Assert.Equal(ImageOrientation.BottomRight, stored.Orientation);
    }

    [Fact]
    public void Orient_RejectsAValueOutsideTheEight()
    {
        using var image = new PixelImage(1, 1, PixelLayout.Grey8);
        Assert.Throws<ArgumentOutOfRangeException>(() => image.Orient((ImageOrientation)9));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PixelImage(1, 1, PixelLayout.Grey8, (ImageOrientation)0));
    }

    public static TheoryData<string> Fixtures() => Tests.Fixtures.Files("orientation");

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void OrientationFixture_IdentifiesAndDecodesUpright(string file)
    {
        var bytes = Tests.Fixtures.Load("orientation", file);
        var expect = Tests.Fixtures.Manifest("orientation")[file];
        var orientation = (ImageOrientation)expect.GetProperty("orientation").GetInt32();

        Assert.Equal(orientation, ImageDecoder.Identify(bytes).Orientation);
        if (expect.GetProperty("outcome").GetString() != "decoded")
            return;

        using var stored = ImageDecoder.DecodePixels(bytes);
        Assert.Equal(orientation, stored.Orientation);
        using var upright = stored.Orient();

        Assert.Equal(expect.GetProperty("uprightWidth").GetInt32(), upright.Width);
        Assert.Equal(expect.GetProperty("uprightHeight").GetInt32(), upright.Height);
        Assert.Equal(expect.GetProperty("uprightRgbaSha256").GetString(), Canonical.Sha256(Canonical.ToRgba(upright)));
    }

    [Fact]
    public void DecodePixels_WithoutExif_IsTopLeft()
    {
        var bytes = Tests.Fixtures.Load("orientation", "orientation6.png");

        using var pixels = ImageDecoder.DecodePixels(bytes, new ImageDecodeOptions { ReadExif = false });

        Assert.Equal(ImageOrientation.TopLeft, pixels.Orientation);
    }
}
