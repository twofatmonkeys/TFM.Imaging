using System.Runtime.InteropServices;
using TFM.Imaging.Internal;
using TFM.Imaging.Tiff;

namespace TFM.Imaging.Tests;

public class TiffTests
{
    private const string Folder = "tiff";

    public static TheoryData<string> Files => Fixtures.Files(Folder);

    [Theory]
    [MemberData(nameof(Files))]
    public void Fixture_DecodesAsTheManifestSays(string file)
    {
        var expect = Fixtures.Manifest(Folder)[file];
        var data = Fixtures.Load(Folder, file);
        string outcome = expect.GetProperty("outcome").GetString()!;

        if (outcome is "unsupported" or "corrupt" or "limit")
        {
            var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data));
            var kind = outcome switch
            {
                "unsupported" => ImagingErrorKind.Unsupported,
                "corrupt" => ImagingErrorKind.Corrupt,
                _ => ImagingErrorKind.LimitExceeded
            };
            Assert.True(kind == error.Kind, $"Expected {kind}, got {error}");
            Assert.Equal(ImageFormat.Tiff, error.Format);
            return;
        }

        using var image = ImageDecoder.Decode(data);
        AssertDescribes(expect, image);

        if (outcome == "encoded")
        {
            Assert.True(image.Pixels.IsEmpty, "Pass-through CCITT data is not decoded");
            Assert.NotNull(image.Encoded);
            Assert.Equal(EncodedImageKind.Ccitt, image.Encoded.Kind);

            var ccitt = expect.GetProperty("ccitt");
            var parameters = image.Encoded.Ccitt!;
            Assert.Equal(ccitt.GetProperty("k").GetInt32(), parameters.K);
            Assert.Equal(ccitt.GetProperty("blackIs1").GetBoolean(), parameters.BlackIs1);
            Assert.Equal(ccitt.GetProperty("encodedByteAlign").GetBoolean(), parameters.EncodedByteAlign);
            Assert.Equal(ccitt.GetProperty("endOfLine").GetBoolean(), parameters.EndOfLine);

            // What a PDF consumer would draw: the handed back data decoded with the handed back
            // parameters, black written as BlackIs1 says, then read as DeviceGray (0 is black).
            using var drawn = DecodeCcitt(image.Encoded.Data.Span, image.Width, image.Height, parameters);
            AssertPixels(expect, drawn);

            using var decodedInstead = ImageDecoder.Decode(data, new ImageDecodeOptions { AllowEncoded = false });
            Assert.Null(decodedInstead.Encoded);
            AssertDescribes(expect, decodedInstead);
            AssertPixels(expect, decodedInstead);
            return;
        }

        Assert.Null(image.Encoded);
        AssertPixels(expect, image);
    }

    public static TheoryData<string> PassThroughFiles()
    {
        var data = new TheoryData<string>();
        foreach (var (file, expect) in Fixtures.Manifest(Folder).OrderBy(e => e.Key))
        {
            if (expect.GetProperty("outcome").GetString() == "encoded")
                data.Add(file);
        }

        return data;
    }

    /// <summary>
    /// RobustnessTests decodes with the default options, which hand single strip CCITT data back
    /// undecoded, so this mutates those fixtures and forces the fax decoder to run on them.
    /// </summary>
    [Theory]
    [MemberData(nameof(PassThroughFiles))]
    public void MutatedCcitt_DecodedInstead_FailsOnlyWithImagingException(string file)
    {
        var original = Fixtures.Load(Folder, file);
        var random = new Random(file.Length * 7919 + original.Length);
        var options = new ImageDecodeOptions { AllowEncoded = false };

        for (int i = 0; i < 200; i++)
        {
            var mutated = (byte[])original.Clone();
            if (i % 4 == 0)
            {
                mutated = mutated[..random.Next(mutated.Length)];
            }
            else
            {
                int flips = 1 + random.Next(8);
                for (int f = 0; f < flips; f++)
                    mutated[random.Next(mutated.Length)] ^= (byte)(1 << random.Next(8));
            }

            try
            {
                using var image = ImageDecoder.Decode(mutated, options);
            }
            catch (ImagingException)
            {
            }
            catch (Exception other)
            {
                Assert.Fail($"{file} mutation {i} threw {other.GetType().Name}: {other.Message}");
            }
        }
    }

    [Fact]
    public void PassThrough_IsASliceOfTheCallersMemory_NotACopy()
    {
        var data = Fixtures.Load(Folder, "ccitt_g4.tif");
        using var image = ImageDecoder.Decode(data);

        Assert.True(MemoryMarshal.TryGetArray(image.Encoded!.Data, out var segment));
        Assert.Same(data, segment.Array);
    }

    [Fact]
    public void PassThrough_OfFillOrder2_IsABitReversedCopy()
    {
        var reversed = Fixtures.Load(Folder, "ccitt_g4_fillorder2.tif");
        var normal = Fixtures.Load(Folder, "ccitt_g4.tif");
        using var fromReversed = ImageDecoder.Decode(reversed);
        using var fromNormal = ImageDecoder.Decode(normal);

        Assert.True(MemoryMarshal.TryGetArray(fromReversed.Encoded!.Data, out var segment));
        Assert.NotSame(reversed, segment.Array);
        Assert.True(fromReversed.Encoded.Data.Span.SequenceEqual(fromNormal.Encoded!.Data.Span));
    }

    [Fact]
    public void SeveralCcittStrips_AreDecoded_EvenWhenEncodedOutputIsAllowed()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "ccitt_g4_strips.tif"));
        Assert.Null(image.Encoded);
        Assert.Equal(ColourModel.Grey, image.Colour);
        Assert.Equal(1, image.BitsPerComponent);
    }

    [Theory]
    [InlineData(false, 0xFF)]
    [InlineData(true, 0x00)]
    public void CcittDecoder_WritesWhiteAsTheOppositeOfBlackIs1(bool blackIs1, byte expected)
    {
        // One T.6 line of 8 pixels: V0 against the imaginary white reference line, which puts
        // the only change at the end of the line, so every pixel is white.
        var output = new byte[1];
        CcittDecoder.Decode([0x80], 8, 1, new CcittParameters(-1, blackIs1, false, false), output, 1);
        Assert.Equal(expected, output[0]);
    }

    [Theory]
    [InlineData(false, 0x00)]
    [InlineData(true, 0xFF)]
    public void CcittDecoder_WritesBlackAsBlackIs1Says(bool blackIs1, byte expected)
    {
        // One T.6 line of 8 pixels: horizontal mode, a white run of 0 (00110101), then a black
        // run of 8 (000101): 001 00110101 000101, padded with zeros.
        var output = new byte[1];
        CcittDecoder.Decode([0x26, 0xA2, 0x80], 8, 1, new CcittParameters(-1, blackIs1, false, false), output, 1);
        Assert.Equal(expected, output[0]);
    }

    [Fact]
    public void CcittDecoder_RejectsAnInvalidCode()
    {
        // 0000000 followed by more zeros is no valid two-dimensional code.
        var error = Assert.Throws<ImagingException>(() =>
            CcittDecoder.Decode([0x01, 0x00, 0x00], 8, 2, new CcittParameters(-1, false, false, false), new byte[2], 1));
        Assert.Equal(ImagingErrorKind.Corrupt, error.Kind);
    }

    [Fact]
    public void CcittDecoder_RejectsDataThatEndsBeforeTheLastRow()
    {
        var data = Fixtures.Load(Folder, "ccitt_g4.tif");
        using var image = ImageDecoder.Decode(data);
        var encoded = image.Encoded!.Data;
        var output = new byte[(image.Width + 7) / 8 * image.Height];

        var error = Assert.Throws<ImagingException>(() =>
            CcittDecoder.Decode(encoded.Span[..(encoded.Length / 2)], image.Width, image.Height, image.Encoded.Ccitt!, output, (image.Width + 7) / 8));
        Assert.Equal(ImagingErrorKind.Corrupt, error.Kind);
    }

    [Fact]
    public void AnImageBeyondMaxPixels_IsLimitExceeded()
    {
        var data = Fixtures.Load(Folder, "pil_rgb_lzw.tif");
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxPixels = 37 * 23 - 1 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
    }

    [Fact]
    public void MaxDecodedBytes_CountsTheAlphaPlane()
    {
        var data = Fixtures.Load(Folder, "rgba_associated_none.tif");
        int pixels = 37 * 23 * 3;
        int alpha = 37 * 23;

        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = pixels + alpha - 1 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);

        using var image = ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = pixels + alpha });
        Assert.True(image.HasAlpha);
    }

    [Fact]
    public void MaxDecodedBytes_CountsTheStripBuffer()
    {
        // 37 x 23 RGBA in one Deflate strip: the RGB output and alpha plane, plus a buffer for
        // the inflated strip, since its four samples per pixel are not the output layout.
        var data = Fixtures.Load(Folder, "pil_rgba_deflate.tif");
        int pixels = 37 * 23 * 3;
        int alpha = 37 * 23;
        int strip = 37 * 23 * 4;

        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = pixels + alpha + strip - 1 }));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);

        using var image = ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = pixels + alpha + strip });
        Assert.True(image.HasAlpha);
    }

    [Fact]
    public void StripsInTheOutputLayout_NeedNoStripBuffer()
    {
        // One RGB Deflate strip inflates straight into the output, so the output alone fits.
        var data = Fixtures.Load(Folder, "pil_rgb_deflate.tif");
        using var image = ImageDecoder.Decode(data, new ImageDecodeOptions { MaxDecodedBytes = 37 * 23 * 3 });
        Assert.Equal(ColourModel.Rgb, image.Colour);
    }

    [Fact]
    public void Exif_IsReadFromTheTiffDirectories()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "exif.tif"));
        Assert.NotNull(image.Exif);
        Assert.Equal("Acme", image.Exif.Find("Make")!.Text);
        Assert.Equal("2024:03:15 10:30:00", image.Exif.Find("DateTimeOriginal")!.Text);
    }

    [Fact]
    public void ReadExifFalse_LeavesExifOut()
    {
        using var image = ImageDecoder.Decode(Fixtures.Load(Folder, "exif.tif"), new ImageDecodeOptions { ReadExif = false });
        Assert.Null(image.Exif);
    }

    [Fact]
    public void Dispose_ReturnsTheBuffers()
    {
        var image = ImageDecoder.Decode(Fixtures.Load(Folder, "pil_rgba_deflate.tif"));
        Assert.False(image.Pixels.IsEmpty);
        Assert.False(image.Alpha.IsEmpty);

        image.Dispose();
        image.Dispose();

        Assert.True(image.Pixels.IsEmpty);
        Assert.True(image.Alpha.IsEmpty);
    }

    [Fact]
    public void Dispose_OfABitReversedPassThrough_IsSafeToRepeat()
    {
        var image = ImageDecoder.Decode(Fixtures.Load(Folder, "ccitt_g4_fillorder2.tif"));
        image.Dispose();
        image.Dispose();
        Assert.True(image.Pixels.IsEmpty);
    }

    private static void AssertDescribes(JsonElement expect, DecodedImage image)
    {
        Assert.Equal(ImageFormat.Tiff, image.Source);
        Assert.Equal(expect.GetProperty("width").GetInt32(), image.Width);
        Assert.Equal(expect.GetProperty("height").GetInt32(), image.Height);
        Assert.Equal(Enum.Parse<ColourModel>(expect.GetProperty("colour").GetString()!), image.Colour);
        Assert.Equal(expect.GetProperty("bitsPerComponent").GetInt32(), image.BitsPerComponent);

        if (expect.TryGetProperty("resolution", out var resolution))
        {
            Assert.Equal(resolution[0].GetDouble(), image.Resolution.Horizontal, 6);
            Assert.Equal(resolution[1].GetDouble(), image.Resolution.Vertical, 6);
            Assert.Equal(Enum.Parse<ResolutionUnit>(resolution[2].GetString()!), image.Resolution.Unit);
        }

        if (expect.TryGetProperty("exif", out var exif))
        {
            Assert.NotNull(image.Exif);
            foreach (var property in exif.EnumerateObject())
            {
                var entry = image.Exif.Find(property.Name);
                Assert.True(entry is not null, $"EXIF {property.Name} is missing");
                if (property.Value.ValueKind == JsonValueKind.String)
                    Assert.Equal(property.Value.GetString(), entry.Text);
                else
                    Assert.Equal(property.Value.GetDouble(), entry.Numbers[0], 6);
            }
        }
    }

    private static void AssertPixels(JsonElement expect, DecodedImage image)
    {
        Assert.Equal(expect.GetProperty("hasAlpha").GetBoolean(), image.HasAlpha);

        if (expect.TryGetProperty("cmykSha256", out var cmyk))
        {
            Assert.Equal(cmyk.GetString(), Canonical.Sha256(image.Pixels.Span));
            return;
        }

        Assert.Equal(expect.GetProperty("rgbaSha256").GetString(), Canonical.Sha256(Canonical.ToRgba(image)));
    }

    private static DecodedImage DecodeCcitt(ReadOnlySpan<byte> data, int width, int height, CcittParameters parameters)
    {
        int stride = (width + 7) / 8;
        var pixels = PooledBuffer.Rent(stride * height);
        CcittDecoder.Decode(data, width, height, parameters, pixels.Span, stride);
        return new DecodedImage(ImageFormat.Tiff, width, height, ColourModel.Grey, 1, pixels);
    }
}
