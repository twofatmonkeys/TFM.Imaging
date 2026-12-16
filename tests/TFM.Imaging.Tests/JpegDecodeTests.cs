using System.IO.Compression;
using TFM.Imaging.Jpeg;

namespace TFM.Imaging.Tests;

/// <summary>
/// JPEG sample decoding against libjpeg-turbo (through Pillow), sample for sample, at full size
/// and at each reduced size. Fixtures and references from generate_jpeg_decode.py.
/// </summary>
public class JpegDecodeTests
{
    private const string Folder = "jpeg-decode";
    private static readonly ImageDecodeOptions Samples = new() { AllowEncoded = false };

    public static TheoryData<string> Files() => Fixtures.Files(Folder);

    [Theory]
    [MemberData(nameof(Files))]
    public void Fixture_MatchesLibjpegTurbo(string file)
    {
        var bytes = Fixtures.Load(Folder, file);
        var expect = Fixtures.Manifest(Folder)[file];

        if (expect.GetProperty("outcome").GetString() == "corrupt")
        {
            var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(bytes, Samples));
            Assert.Equal(ImagingErrorKind.Corrupt, error.Kind);
            return;
        }

        using (var image = ImageDecoder.Decode(bytes, Samples))
        {
            Assert.Null(image.Encoded);
            Assert.Equal(expect.GetProperty("colour").GetString(), image.Colour.ToString());
            AssertSamples(image, expect, "full size");
        }

        if (!expect.TryGetProperty("reduced", out var reduced))
            return;

        foreach (var entry in reduced.EnumerateArray())
        {
            int scale = entry.GetProperty("scale").GetInt32();
            var target = new ImageSize(entry.GetProperty("width").GetInt32(), entry.GetProperty("height").GetInt32());
            using var image = ImageDecoder.Decode(bytes, Samples with { TargetSize = target });
            AssertSamples(image, entry, $"1/{scale}");
        }
    }

    private static void AssertSamples(DecodedImage image, JsonElement expect, string what)
    {
        Assert.Equal(expect.GetProperty("width").GetInt32(), image.Width);
        Assert.Equal(expect.GetProperty("height").GetInt32(), image.Height);
        Assert.Equal(8, image.BitsPerComponent);

        var actual = image.Pixels.Span;
        if (Canonical.Sha256(actual) == expect.GetProperty("sha256").GetString())
            return;

        // Report how far off, so a rounding slip reads differently from a wrong algorithm.
        using var gz = new GZipStream(new MemoryStream(Fixtures.Load(Folder, expect.GetProperty("expected").GetString()!)), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        gz.CopyTo(raw);
        var reference = raw.ToArray();
        Assert.Equal(reference.Length, actual.Length);

        int maxDiff = 0, differing = 0, first = -1;
        long total = 0;
        for (int i = 0; i < reference.Length; i++)
        {
            int diff = Math.Abs(reference[i] - actual[i]);
            if (diff == 0)
                continue;
            differing++;
            total += diff;
            maxDiff = Math.Max(maxDiff, diff);
            if (first < 0)
                first = i;
        }

        int components = image.ComponentCount;
        Assert.Fail($"{what}: {differing:N0} of {reference.Length:N0} samples differ, max {maxDiff}, mean {(double)total / reference.Length:F4}; " +
            $"first at pixel ({first / components % image.Width}, {first / components / image.Width}) component {first % components}: " +
            $"expected {reference[first]}, got {actual[first]}.");
    }

    [Fact]
    public void Default_StillPassesJpegThroughUndecoded()
    {
        var bytes = Fixtures.Load(Folder, "progressive_420_64x48.jpg");

        using var image = ImageDecoder.Decode(bytes);

        Assert.NotNull(image.Encoded);
        Assert.Equal(EncodedImageKind.Jpeg, image.Encoded.Kind);
        Assert.True(image.Pixels.IsEmpty);
    }

    [Fact]
    public void TargetSize_PicksTheLargestReductionThatStaysAtLeastThatBig()
    {
        var bytes = Fixtures.Load(Folder, "baseline_420_64x48.jpg");

        (int Width, int Height) DecodedAt(int width, int height)
        {
            using var image = ImageDecoder.Decode(bytes, Samples with { TargetSize = new ImageSize(width, height) });
            return (image.Width, image.Height);
        }

        Assert.Equal((64, 48), DecodedAt(64, 48));
        Assert.Equal((64, 48), DecodedAt(33, 10));
        Assert.Equal((32, 24), DecodedAt(32, 24));
        Assert.Equal((32, 24), DecodedAt(17, 7));
        Assert.Equal((16, 12), DecodedAt(16, 12));
        Assert.Equal((8, 6), DecodedAt(8, 6));
        Assert.Equal((8, 6), DecodedAt(1, 1));
    }

    [Fact]
    public void TargetSize_IsIgnoredByOtherFormats()
    {
        var bytes = Fixtures.Load("png", "filter_none_rgb8.png");
        using var full = ImageDecoder.Decode(bytes, Samples);

        using var image = ImageDecoder.Decode(bytes, Samples with { TargetSize = new ImageSize(1, 1) });

        Assert.Equal(full.Width, image.Width);
    }

    [Fact]
    public void TargetSize_MustBePositive()
    {
        var bytes = Fixtures.Load(Folder, "baseline_420_64x48.jpg");

        Assert.Throws<ArgumentOutOfRangeException>(() => ImageDecoder.Decode(bytes, Samples with { TargetSize = new ImageSize(0, 5) }));
    }

    [Fact]
    public void Progressive_CountsItsCoefficientsAgainstTheLimit()
    {
        // 64 x 48 progressive 4:2:0: output 9,216 bytes, planes 4,608 + 2 x 1,024 bytes, and
        // coefficients 2 bytes a sample on top. Enough for the samples alone is not enough.
        var bytes = Fixtures.Load(Folder, "progressive_420_64x48.jpg");
        var limited = Samples with { MaxDecodedBytes = 9_216 + 4_608 + 2_048 + 1_000 };

        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(bytes, limited));

        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
        using (ImageDecoder.Decode(Fixtures.Load(Folder, "baseline_420_64x48.jpg"), limited))
        {
        }
    }

    [Fact]
    public void DecodePixels_DecodesJpegAndKeepsItsOrientation()
    {
        var bytes = Fixtures.Load("orientation", "orientation6.jpg");

        using var pixels = ImageDecoder.DecodePixels(bytes);
        using var upright = pixels.Orient();

        Assert.Equal(PixelLayout.Rgb8, pixels.Layout);
        Assert.Equal(ImageOrientation.RightTop, pixels.Orientation);
        Assert.Equal((5, 3), (pixels.Width, pixels.Height));
        Assert.Equal((3, 5), (upright.Width, upright.Height));
    }

    [Fact]
    public void DecodePixels_Cmyk_IsConvertedNaively()
    {
        var bytes = Fixtures.Load(Folder, "cmyk_adobe.jpg");
        using var decoded = ImageDecoder.Decode(bytes, Samples);

        using var pixels = ImageDecoder.DecodePixels(bytes);

        var cmyk = decoded.Pixels.Span;
        var rgb = pixels.Pixels.Span;
        for (int p = 0; p < decoded.Width * decoded.Height; p++)
        {
            for (int c = 0; c < 3; c++)
                Assert.Equal(255 - Math.Min(255, cmyk[4 * p + c] + cmyk[4 * p + 3]), rgb[3 * p + c]);
        }
    }

    /// <summary>
    /// The map of non-zero coefficients that a progressive refinement scan walks: a bit for each
    /// zigzag position, the same from the vector and the scalar form.
    /// </summary>
    [Fact]
    public void NonZero_VectorMatchesScalar_AndMarksZigzagPositions()
    {
        var random = new Random(9);
        var block = new short[64];
        for (int round = 0; round < 5000; round++)
        {
            Array.Clear(block);
            int filled = round % 66;
            for (int i = 0; i < filled; i++)
                block[random.Next(64)] = (short)(round % 3 == 0 ? short.MinValue : random.Next(-3, 4));

            ulong expected = 0;
            for (int k = 0; k < 64; k++)
            {
                if (block[JpegDecoder.NaturalOrder[k]] != 0)
                    expected |= 1UL << k;
            }

            Assert.Equal(expected, JpegDecoder.NonZero(block, vectorised: false));
            Assert.Equal(expected, JpegDecoder.NonZero(block, vectorised: true));
        }
    }
}
