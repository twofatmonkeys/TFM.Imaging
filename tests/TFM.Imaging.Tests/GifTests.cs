namespace TFM.Imaging.Tests;

public class GifTests
{
    private const string Folder = "gif";

    public static TheoryData<string> Files => Fixtures.Files(Folder);

    [Theory]
    [MemberData(nameof(Files))]
    public void Fixture_DecodesAsTheManifestSays(string file)
    {
        var expect = Fixtures.Manifest(Folder)[file];
        var data = Fixtures.Load(Folder, file);

        if (expect.GetProperty("outcome").GetString() == "corrupt")
        {
            var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data));
            Assert.Equal(ImagingErrorKind.Corrupt, error.Kind);
            Assert.Equal(ImageFormat.Gif, error.Format);
            return;
        }

        using var image = ImageDecoder.Decode(data);

        Assert.Equal(ImageFormat.Gif, image.Source);
        Assert.Null(image.Encoded);
        Assert.Equal(ColourModel.Indexed, image.Colour);
        Assert.Equal(expect.GetProperty("width").GetInt32(), image.Width);
        Assert.Equal(expect.GetProperty("height").GetInt32(), image.Height);
        Assert.Equal(expect.GetProperty("bitsPerComponent").GetInt32(), image.BitsPerComponent);
        Assert.Equal(expect.GetProperty("paletteSize").GetInt32(), image.Palette.Length / 3);
        Assert.Equal(expect.GetProperty("hasAlpha").GetBoolean(), image.HasAlpha);

        var key = expect.GetProperty("colourKey");
        if (key.ValueKind == JsonValueKind.Null)
            Assert.Null(image.ColourKey);
        else
            Assert.Equal(key.EnumerateArray().Select(e => e.GetInt32()), image.ColourKey!.Ranges);

        Assert.Equal(expect.GetProperty("rgbaSha256").GetString(), Canonical.Sha256(Canonical.ToRgba(image)));
    }

    [Fact]
    public void AnImageBeyondMaxPixels_IsLimitExceeded()
    {
        var data = Fixtures.Load(Folder, "colours_256.gif");
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxPixels = 48 * 40 - 1 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
        Assert.Equal(ImageFormat.Gif, error.Format);
    }

    [Fact]
    public void AnImageBeyondMaxDecodedBytes_IsLimitExceeded()
    {
        // 48 x 40 at 8 bits is 1920 bytes.
        var data = Fixtures.Load(Folder, "colours_256.gif");
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = 1919 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
    }

    [Fact]
    public void TheLimitsCountTheAlphaPlane()
    {
        // 32 x 24 at 8 bits is 768 bytes; with its alpha plane it is 1536.
        var data = Fixtures.Load(Folder, "offset_frame_full_palette.gif");
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = 1535 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);

        using var image = ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = 1536 });
        Assert.True(image.HasAlpha);
    }

    [Fact]
    public void AHugeLogicalScreen_IsRefusedBeforeAnythingIsAllocated()
    {
        var data = Fixtures.Load(Folder, "colours_4.gif");
        data[6] = data[7] = data[8] = data[9] = 0xFF;
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
    }

    [Fact]
    public void PixelsAreStoredPacked_AtTheTablesDepth()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "colours_2.gif"));
        Assert.Equal(1, image.BitsPerComponent);
        Assert.Equal((41 + 7) / 8, image.Stride);
        Assert.Equal(image.Stride * image.Height, image.Pixels.Length);
    }

    [Fact]
    public void AnyCutAfterTheImageDataStarts_StillDecodes()
    {
        // Browsers show as much of a truncated GIF as arrived, so a document still renders. Once
        // a prefix of the file decodes, every longer prefix must too, at the screen's size. The
        // first 6 bytes are the signature, without which the data is not recognised as GIF.
        var data = Fixtures.Load(Folder, "interlaced.gif");
        bool decoded = false;
        for (int length = 6; length < data.Length; length++)
        {
            try
            {
                using var image = ImageDecoder.Decode(data.AsMemory(0, length));
                Assert.Equal((30, 37), (image.Width, image.Height));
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
    public void ATruncatedImage_IsFilledWithIndexZero_WhenThereIsNoTransparentIndex()
    {
        // The data covers about half of the 30 x 20 frame; the bottom row was never reached.
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "truncated.gif"));
        var lastRow = image.Pixels.Span.Slice((image.Height - 1) * image.Stride, image.Stride);
        Assert.Equal(-1, lastRow[..(30 * 2 / 8)].IndexOfAnyExcept((byte)0));
        Assert.Null(image.ColourKey);
    }

    [Fact]
    public void ATruncatedImage_IsFilledWithTheTransparentIndex_WhenThereIsOne()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "truncated_interlaced_transparent.gif"));
        Assert.Equal(new[] { 7, 7 }, image.ColourKey!.Ranges);

        // Interlaced: the last pass (the odd rows) is the one the cut lost, so the last odd row
        // is fill, while the last row (36, in the second pass) was decoded.
        var lastOddRow = image.Pixels.Span.Slice((image.Height - 2) * image.Stride, image.Stride);
        Assert.Equal(-1, lastOddRow.IndexOfAnyExcept((byte)7));
        var lastRow = image.Pixels.Span.Slice((image.Height - 1) * image.Stride, image.Stride);
        Assert.NotEqual(-1, lastRow.IndexOfAnyExcept((byte)7));
    }

    [Fact]
    public void OnlyTheFirstFrameOfAnAnimation_IsDecoded()
    {
        var data = Fixtures.Load(Folder, "animated.gif");
        using var image = ImageDecoder.Decode(data);
        Assert.Equal(new[] { 5, 5 }, image.ColourKey!.Ranges);

        // Cutting the file right after the first frame changes nothing.
        int secondFrame = IndexOfImageDescriptor(data, 2);
        using var firstOnly = ImageDecoder.Decode(data.AsMemory(0, secondFrame));
        Assert.Equal(Canonical.Sha256(Canonical.ToRgba(image)), Canonical.Sha256(Canonical.ToRgba(firstOnly)));
    }

    [Fact]
    public void Dispose_ReturnsTheBuffers_AndCanBeCalledTwice()
    {
        var image = ImageDecoder.Decode(Fixtures.Load(Folder, "offset_frame_full_palette.gif"));
        Assert.False(image.Pixels.IsEmpty);
        Assert.False(image.Alpha.IsEmpty);

        image.Dispose();
        image.Dispose();

        Assert.True(image.Pixels.IsEmpty);
        Assert.True(image.Alpha.IsEmpty);
        Assert.False(image.Palette.IsEmpty);
    }

    [Fact]
    public void DecodingIsRepeatable_WithPooledBuffersReused()
    {
        // Rented buffers come back dirty; every output byte must still be written each time.
        var data = Fixtures.Load(Folder, "offset_frame_opaque.gif");
        string first;
        using (var image = ImageDecoder.Decode(data))
            first = Canonical.Sha256(image.Pixels.Span);

        for (int i = 0; i < 5; i++)
        {
            ImageDecoder.Decode(Fixtures.Load(Folder, "max_code_size.gif")).Dispose();

            using var again = ImageDecoder.Decode(data);
            Assert.Equal(first, Canonical.Sha256(again.Pixels.Span));
        }
    }

    /// <summary>The offset of the n-th image descriptor, found by walking the blocks.</summary>
    private static int IndexOfImageDescriptor(byte[] data, int n)
    {
        int pos = 13 + ((data[10] & 0x80) != 0 ? 3 * (2 << (data[10] & 7)) : 0);
        while (true)
        {
            if (data[pos] == 0x2C)
            {
                if (--n == 0)
                    return pos;
                byte flags = data[pos + 9];
                pos += 10 + ((flags & 0x80) != 0 ? 3 * (2 << (flags & 7)) : 0) + 1;
            }
            else
            {
                pos += 2;
            }

            while (data[pos] != 0)
                pos += data[pos] + 1;
            pos++;
        }
    }
}
