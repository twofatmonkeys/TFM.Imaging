namespace TFM.Imaging.Tests;

public class BmpTests
{
    private const string Folder = "bmp";

    public static TheoryData<string> Files => Fixtures.Files(Folder);

    [Theory]
    [MemberData(nameof(Files))]
    public void Fixture_DecodesAsTheManifestSays(string file)
    {
        var expect = Fixtures.Manifest(Folder)[file];
        var data = Fixtures.Load(Folder, file);
        Assert.Equal(ImageFormat.Bmp, ImageDecoder.DetectFormat(data));

        string outcome = expect.GetProperty("outcome").GetString()!;
        if (outcome != "decoded")
        {
            var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data));
            Assert.Equal(outcome == "corrupt" ? ImagingErrorKind.Corrupt : ImagingErrorKind.Unsupported, error.Kind);
            Assert.Equal(ImageFormat.Bmp, error.Format);
            return;
        }

        using var image = ImageDecoder.Decode(data);

        Assert.Equal(ImageFormat.Bmp, image.Source);
        Assert.Null(image.Encoded);
        Assert.Null(image.ColourKey);
        Assert.Equal(Enum.Parse<ColourModel>(expect.GetProperty("colour").GetString()!), image.Colour);
        Assert.Equal(expect.GetProperty("width").GetInt32(), image.Width);
        Assert.Equal(expect.GetProperty("height").GetInt32(), image.Height);
        Assert.Equal(expect.GetProperty("bitsPerComponent").GetInt32(), image.BitsPerComponent);
        Assert.Equal(expect.GetProperty("paletteSize").GetInt32(), image.Palette.Length / 3);
        Assert.Equal(expect.GetProperty("hasAlpha").GetBoolean(), image.HasAlpha);

        var resolution = expect.GetProperty("resolution");
        if (resolution.ValueKind == JsonValueKind.Null)
        {
            Assert.False(image.Resolution.IsKnown);
        }
        else
        {
            Assert.Equal(ResolutionUnit.PixelsPerCentimetre, image.Resolution.Unit);
            Assert.Equal(resolution[0].GetDouble(), image.Resolution.Horizontal);
            Assert.Equal(resolution[1].GetDouble(), image.Resolution.Vertical);
        }

        Assert.Equal(expect.GetProperty("rgbaSha256").GetString(), Canonical.Sha256(Canonical.ToRgba(image)));
    }

    [Fact]
    public void PaletteRows_AreCopiedPacked_AtTheirOwnDepth()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "pal1.bmp"));
        Assert.Equal(1, image.BitsPerComponent);
        Assert.Equal((37 + 7) / 8, image.Stride);
        Assert.Equal(image.Stride * image.Height, image.Pixels.Length);
    }

    [Fact]
    public void AnImageBeyondMaxPixels_IsLimitExceeded()
    {
        var data = Fixtures.Load(Folder, "pal8.bmp");
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxPixels = 33 * 17 - 1 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
        Assert.Equal(ImageFormat.Bmp, error.Format);
    }

    [Fact]
    public void AnImageBeyondMaxDecodedBytes_IsLimitExceeded()
    {
        // 23 x 11 RGB is 759 bytes.
        var data = Fixtures.Load(Folder, "rgb24.bmp");
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = 758 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);

        using var image = ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = 759 });
        Assert.False(image.HasAlpha);
    }

    [Fact]
    public void TheLimitsCountAnAlphaMask_BeforeDecoding()
    {
        // 14 x 6 RGB is 252 bytes; the alpha plane the 32-bit layout carries makes it 336.
        var data = Fixtures.Load(Folder, "rgb32_alpha.bmp");
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = 335 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);

        using var image = ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = 336 });
        Assert.True(image.HasAlpha);
    }

    [Fact]
    public void TheLimitsCountTheAlphaPlane_ThatSkippedPixelsNeed()
    {
        // 12 x 5 at 8 bits is 60 bytes; the delta's skipped pixels need a 60-byte alpha plane too.
        var data = Fixtures.Load(Folder, "rle8_delta.bmp");
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = 119 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);

        using var image = ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = 120 });
        Assert.True(image.HasAlpha);
    }

    [Fact]
    public void AHugeSize_IsRefusedBeforeAnythingIsAllocated()
    {
        // An RLE header can claim any size over a few bytes of data.
        var data = Fixtures.Load(Folder, "rle8.bmp");
        BitConverter.GetBytes(60_000).CopyTo(data, 18);
        BitConverter.GetBytes(60_000).CopyTo(data, 22);
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
    }

    [Theory]
    [InlineData("pal4.bmp")]
    [InlineData("rgb24.bmp")]
    [InlineData("rgb32_alpha.bmp")]
    [InlineData("rgb16_565.bmp")]
    [InlineData("rle8.bmp")]
    [InlineData("rle4.bmp")]
    [InlineData("rle24.bmp")]
    public void AnyCutAfterThePixelsStart_StillDecodes(string file)
    {
        // Browsers show as much of a truncated BMP as arrived, so a document still renders. Once a
        // prefix decodes, every longer prefix must too, at the full size, with what is missing
        // transparent.
        var data = Fixtures.Load(Folder, file);
        using var whole = ImageDecoder.Decode(data);
        bool decoded = false;
        for (int length = 18; length < data.Length; length++)
        {
            try
            {
                using var image = ImageDecoder.Decode(data.AsMemory(0, length));
                Assert.Equal((whole.Width, whole.Height), (image.Width, image.Height));
                decoded = true;
            }
            catch (ImagingException error)
            {
                Assert.False(decoded, $"A {length} byte prefix failed after a shorter one decoded: {error.Message}");
                Assert.Equal(ImagingErrorKind.Corrupt, error.Kind);
            }
        }

        Assert.True(decoded);
    }

    [Fact]
    public void Dispose_ReturnsTheBuffers_AndCanBeCalledTwice()
    {
        var image = ImageDecoder.Decode(Fixtures.Load(Folder, "rgb32_alpha.bmp"));
        Assert.False(image.Pixels.IsEmpty);
        Assert.False(image.Alpha.IsEmpty);

        image.Dispose();
        image.Dispose();

        Assert.True(image.Pixels.IsEmpty);
        Assert.True(image.Alpha.IsEmpty);
    }

    [Theory]
    [InlineData("pal8_truncated.bmp")]
    [InlineData("rgb32_zero_alpha_truncated.bmp")]
    [InlineData("rle8_delta.bmp")]
    [InlineData("rle4_delta.bmp")]
    public void DecodingIsRepeatable_WithPooledBuffersReused(string file)
    {
        // Rented buffers come back dirty; every output byte must still be written each time.
        var data = Fixtures.Load(Folder, file);
        string first;
        using (var image = ImageDecoder.Decode(data))
            first = Canonical.Sha256(image.Pixels.Span) + Canonical.Sha256(image.Alpha.Span);

        for (int i = 0; i < 5; i++)
        {
            using (var noise = ImageDecoder.Decode(Fixtures.Load(Folder, "rgb32_alpha.bmp")))
            {
                noise.Pixels.ToArray();
            }

            using var again = ImageDecoder.Decode(data);
            Assert.Equal(first, Canonical.Sha256(again.Pixels.Span) + Canonical.Sha256(again.Alpha.Span));
        }
    }

    [Theory]
    [InlineData(new byte[] { (byte)'B', (byte)'M' })]
    [InlineData(new byte[] { (byte)'B', (byte)'M', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 })]
    [InlineData(new byte[] { (byte)'B', (byte)'M', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 13, 0, 0, 0 })]
    [InlineData(new byte[] { (byte)'B', (byte)'M', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0 })]
    public void BMAlone_IsNotEnoughToBeABmp(byte[] data)
    {
        Assert.Equal(ImageFormat.Unknown, ImageDecoder.DetectFormat(data));
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data));
        Assert.Equal(ImagingErrorKind.Unsupported, error.Kind);
    }
}
