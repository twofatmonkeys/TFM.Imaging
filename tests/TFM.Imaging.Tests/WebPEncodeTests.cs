using System.Buffers.Binary;
using TFM.Imaging.WebP;
using TFM.Imaging.WebP.Lossless;

namespace TFM.Imaging.Tests;

/// <summary>
/// WebP encoding through the public API. Lossless: exact round trip of every lossless fixture at
/// both efforts, the bytes and file size against Pillow's (libwebp's) output from
/// generate_webp_lossless_refs.py at method 0 (the default) and method 4
/// (<see cref="WebPEncodeOptions.HigherEffort"/>), the container, the limits, the options, and the
/// headerless alpha stream used for ALPH chunks, which is libwebp's at methods 3 and 4.
/// Lossy: the container around the VP8 frame, and alpha carried losslessly in an ALPH chunk. That
/// a lossy file, with or without alpha, is what libwebp writes is Vp8EncoderTests' to check; the
/// alpha chunk's parts are in WebPAlphaEncodeTests.
/// </summary>
public class WebPEncodeTests
{
    private const string Folder = "webp-lossless";

    /// <summary>How much larger than libwebp's method 4 file ours may be.</summary>
    private const double SizeMargin = 1.15;

    private static readonly WebPEncodeOptions Lossless = new() { Lossless = true };
    private static readonly WebPEncodeOptions LosslessHigherEffort = new() { Lossless = true, HigherEffort = true };

    public static TheoryData<string, string> LosslessFixtures()
    {
        var data = new TheoryData<string, string>();
        foreach (var folder in new[] { "png", "gif", "bmp", "tiff", "ico", "resize", Folder })
        {
            foreach (var (file, entry) in Fixtures.Manifest(folder))
            {
                if (entry.GetProperty("outcome").GetString() == "decoded")
                    data.Add(folder, file);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(LosslessFixtures))]
    public void RoundTripsEveryLosslessFixture(string folder, string file)
    {
        PixelImage source;
        try
        {
            source = ImageDecoder.DecodePixels(Fixtures.Load(folder, file));
        }
        catch (ImagingException)
        {
            // Decoded only with options the manifest gives; not this test's concern.
            return;
        }

        using (source)
        {
            var encoded = ImageEncoder.EncodeWebP(source, Lossless);
            AssertRoundTrips(source, encoded);
            EncodeTests.Dump($"{folder}_{file}.webp", encoded, source);

            var higher = ImageEncoder.EncodeWebP(source, LosslessHigherEffort);
            AssertRoundTrips(source, higher);
            EncodeTests.Dump($"{folder}_{file}.higher.webp", higher, source);
        }
    }

    public static TheoryData<string> References()
    {
        var data = new TheoryData<string>();
        foreach (var (file, entry) in Fixtures.Manifest(Folder))
        {
            if (entry.TryGetProperty("pillowLosslessSize", out _))
                data.Add(file);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(References))]
    public void HigherEffort_IsByteForByteWhatLibwebpWritesAtMethod4(string file)
    {
        // The cost arithmetic is integer, apart from logarithms of counts of 65,536 and over,
        // which these sources are too small to reach, so the bytes are the same on every runtime.
        var expect = Fixtures.Manifest(Folder)[file];
        using var source = ImageDecoder.DecodePixels(Fixtures.Load(Folder, file));
        int quality = expect.GetProperty("pillowQuality").GetInt32();
        Assert.Equal(4, expect.GetProperty("pillowMethod").GetInt32());

        var encoded = ImageEncoder.EncodeWebP(source, new WebPEncodeOptions { Lossless = true, Quality = quality, HigherEffort = true });

        Assert.Equal(expect.GetProperty("pillowLosslessSize").GetInt32(), encoded.Length);
        Assert.Equal(expect.GetProperty("pillowLosslessSha256").GetString(), Canonical.Sha256(encoded));
    }

    [Theory]
    [MemberData(nameof(References))]
    public void Default_IsByteForByteWhatLibwebpWritesAtMethod0(string file)
    {
        using var source = ImageDecoder.DecodePixels(Fixtures.Load(Folder, file));
        var expect = Fixtures.Manifest(Folder)[file].GetProperty("pillowEfforts").EnumerateArray().Single(e => e.GetProperty("method").GetInt32() == 0);

        var encoded = ImageEncoder.EncodeWebP(source, new WebPEncodeOptions { Lossless = true, Quality = expect.GetProperty("quality").GetInt32() });

        Assert.Equal(expect.GetProperty("size").GetInt32(), encoded.Length);
        Assert.Equal(expect.GetProperty("sha256").GetString(), Canonical.Sha256(encoded));
    }

    public static TheoryData<string, int, int> EffortReferences()
    {
        var data = new TheoryData<string, int, int>();
        foreach (var (file, entry) in Fixtures.Manifest(Folder))
        {
            if (!entry.TryGetProperty("pillowEfforts", out var efforts))
                continue;
            foreach (var effort in efforts.EnumerateArray())
                data.Add(file, effort.GetProperty("method").GetInt32(), effort.GetProperty("quality").GetInt32());
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EffortReferences))]
    public void EveryMethodUsed_IsByteForByteWhatLibwebpWrites(string file, int method, int quality)
    {
        // Method 0 at the caller's quality is the default; methods 3 and 4 at 8 times the method
        // are how the alpha plane of a lossy file is coded, which the public API reaches only
        // inside an ALPH chunk.
        using var source = ImageDecoder.DecodePixels(Fixtures.Load(Folder, file));
        var expect = Fixtures.Manifest(Folder)[file].GetProperty("pillowEfforts").EnumerateArray()
            .Single(e => e.GetProperty("method").GetInt32() == method && e.GetProperty("quality").GetInt32() == quality);
        using var stream = new MemoryStream();

        WebPEncoder.EncodeLossless(source, quality, method, stream);

        var encoded = stream.ToArray();
        Assert.Equal(expect.GetProperty("size").GetInt32(), encoded.Length);
        Assert.Equal(expect.GetProperty("sha256").GetString(), Canonical.Sha256(encoded));
        AssertRoundTrips(source, encoded);
        EncodeTests.Dump($"method{method}_q{quality}_{file}.webp", encoded, source);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    [InlineData(6)]
    public void MethodNotPorted_Throws(int method)
    {
        using var image = new PixelImage(4, 4, PixelLayout.Rgb8);
        Assert.Throws<ArgumentOutOfRangeException>(() => WebPEncoder.EncodeLossless(image, 75, method, new MemoryStream()));
        Assert.Throws<ArgumentOutOfRangeException>(() => Vp8LEncoder.EncodeAlphaStream(new byte[16], 4, 4, method, new MemoryStream()));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void AlphaStream_IsWhatLibwebpWritesForThePlane(int method)
    {
        // The source holds an alpha plane the way libwebp hands one to its lossless coder: alpha
        // in green, the rest zero. An ALPH stream is that image's VP8L stream without the five
        // bytes of signature and size, coded at the lossy method and 8 times it as quality.
        const string file = "source_alpha_plane_96x64.png";
        using var source = ImageDecoder.DecodePixels(Fixtures.Load(Folder, file));
        var plane = new byte[source.Width * source.Height];
        for (int i = 0; i < plane.Length; i++)
            plane[i] = source.Pixels.Span[4 * i + 1];
        using var whole = new MemoryStream();
        WebPEncoder.EncodeLossless(source, 8 * method, method, whole);
        var expect = Fixtures.Manifest(Folder)[file].GetProperty("pillowEfforts").EnumerateArray().Single(e => e.GetProperty("method").GetInt32() == method);
        Assert.Equal(expect.GetProperty("sha256").GetString(), Canonical.Sha256(whole.ToArray()));

        using var stream = new MemoryStream();
        int length = Vp8LEncoder.EncodeAlphaStream(plane, source.Width, source.Height, method, stream);

        // RIFF header (12), chunk header (8), signature (1), size and flags (4), then the stream and a pad byte if odd.
        Assert.True(whole.ToArray().AsSpan(25, length).SequenceEqual(stream.ToArray()));
        Assert.InRange(whole.Length - 25 - length, 0, 1);
    }

    [Theory]
    [MemberData(nameof(References))]
    public void Size_IsCloseToLibwebpMethod4(string file)
    {
        var expect = Fixtures.Manifest(Folder)[file];
        using var source = ImageDecoder.DecodePixels(Fixtures.Load(Folder, file));
        int quality = expect.GetProperty("pillowQuality").GetInt32();

        var encoded = ImageEncoder.EncodeWebP(source, new WebPEncodeOptions { Lossless = true, Quality = quality, HigherEffort = true });

        int reference = expect.GetProperty("pillowLosslessSize").GetInt32();
        double ratio = (double)encoded.Length / reference;
        Assert.True(ratio <= SizeMargin, $"{encoded.Length:N0} bytes against libwebp's {reference:N0}: {ratio:F3} times.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(50)]
    [InlineData(76)]
    [InlineData(100)]
    public void EveryQuality_RoundTrips(int quality)
    {
        // Quality switches the colour cache (above 25), path finding (25 and above), the search
        // window and the clustering; each must still give back the pixels, at either effort.
        foreach (var file in new[] { "source_photo_rgb_128x96.png", "source_rgba_alpha_ramp_96x64.png", "source_palette_16_80x60.png", "source_diagram_200x120.png" })
        {
            using var source = ImageDecoder.DecodePixels(Fixtures.Load(Folder, file));
            foreach (bool higherEffort in new[] { false, true })
            {
                var encoded = ImageEncoder.EncodeWebP(source, new WebPEncodeOptions { Lossless = true, Quality = quality, HigherEffort = higherEffort });
                AssertRoundTrips(source, encoded);
                EncodeTests.Dump($"quality{quality}_{(higherEffort ? "higher_" : "")}{file}.webp", encoded, source);
            }
        }
    }

    [Fact]
    public void HigherEffort_WritesASmallerLosslessFile()
    {
        using var source = ImageDecoder.DecodePixels(Fixtures.Load(Folder, "source_photo_rgb_257x129.png"));

        var lower = ImageEncoder.EncodeWebP(source, Lossless);
        var higher = ImageEncoder.EncodeWebP(source, LosslessHigherEffort);

        Assert.True(higher.Length < lower.Length, $"{higher.Length:N0} bytes with HigherEffort, {lower.Length:N0} without.");
    }

    [Theory]
    [InlineData(PixelLayout.Grey8)]
    [InlineData(PixelLayout.Rgb8)]
    [InlineData(PixelLayout.Rgba8)]
    public void OnePixel_RoundTrips(PixelLayout layout)
    {
        using var image = new PixelImage(1, 1, layout);
        image.Pixels.Span.Fill(77);

        var encoded = ImageEncoder.EncodeWebP(image, Lossless);

        AssertRoundTrips(image, encoded);
        EncodeTests.Dump($"one_pixel_{layout}.webp", encoded, image);
    }

    [Fact]
    public void AlphaHint_IsSetOnlyWhenAlphaIsUsed()
    {
        using var opaque = new PixelImage(8, 8, PixelLayout.Rgba8);
        var p = opaque.Pixels.Span;
        for (int i = 0; i < p.Length; i += 4)
        {
            p[i] = (byte)i;
            p[i + 3] = 255;
        }

        using var translucent = opaque.Crop(0, 0, 8, 8);
        translucent.Pixels.Span[4 * 9 + 3] = 254;

        Assert.False(AlphaHint(ImageEncoder.EncodeWebP(opaque, Lossless)));
        Assert.True(AlphaHint(ImageEncoder.EncodeWebP(translucent, Lossless)));

        using var decodedOpaque = ImageDecoder.DecodePixels(ImageEncoder.EncodeWebP(opaque, Lossless));
        Assert.Equal(PixelLayout.Rgb8, decodedOpaque.Layout);
        AssertRoundTrips(translucent, ImageEncoder.EncodeWebP(translucent, Lossless));
    }

    [Fact]
    public void TransparentPixels_KeepTheirColour()
    {
        // libwebp zeroes the colour under alpha 0 unless told to be exact; this encoder is exact.
        using var image = new PixelImage(5, 3, PixelLayout.Rgba8);
        new Random(3).NextBytes(image.Pixels.Span);
        for (int i = 3; i < image.Pixels.Length; i += 8)
            image.Pixels.Span[i] = 0;

        AssertRoundTrips(image, ImageEncoder.EncodeWebP(image, Lossless));
    }

    [Theory]
    [InlineData(2, 33, 7)]
    [InlineData(3, 17, 5)]
    [InlineData(4, 9, 9)]
    [InlineData(5, 31, 3)]
    [InlineData(16, 47, 11)]
    [InlineData(17, 20, 20)]
    [InlineData(256, 40, 40)]
    public void Palettes_RoundTripAtEveryBundling(int colours, int width, int height)
    {
        // 2 colours bundle 8 pixels a byte, 3 and 4 bundle 4, up to 16 bundle 2; above, none.
        using var image = new PixelImage(width, height, PixelLayout.Rgba8);
        var p = image.Pixels.Span;
        for (int i = 0; i < width * height; i++)
        {
            int c = (i * 7 + i / width) % colours;
            p[4 * i] = (byte)(c * 37);
            p[4 * i + 1] = (byte)(c * 11);
            p[4 * i + 2] = (byte)(c * 5);
            p[4 * i + 3] = (byte)(c == 0 ? 0 : 255 - c / 3);
        }

        var encoded = ImageEncoder.EncodeWebP(image, Lossless);

        AssertRoundTrips(image, encoded);
        EncodeTests.Dump($"palette_{colours}_{width}x{height}.webp", encoded, image);

        var higher = ImageEncoder.EncodeWebP(image, LosslessHigherEffort);
        AssertRoundTrips(image, higher);
        EncodeTests.Dump($"palette_{colours}_{width}x{height}.higher.webp", higher, image);
    }

    [Fact]
    public void NoisyImage_RoundTrips()
    {
        // Incompressible data exercises long literal runs, large colour caches and the clustering
        // of many distinct histograms.
        using var image = new PixelImage(300, 200, PixelLayout.Rgba8);
        new Random(5).NextBytes(image.Pixels.Span);

        var encoded = ImageEncoder.EncodeWebP(image, Lossless);

        AssertRoundTrips(image, encoded);
        EncodeTests.Dump("noise_300x200.webp", encoded, image);

        var higher = ImageEncoder.EncodeWebP(image, LosslessHigherEffort);
        AssertRoundTrips(image, higher);
        EncodeTests.Dump("noise_300x200.higher.webp", higher, image);
    }

    [Fact]
    public void LongRuns_RoundTrip()
    {
        // Runs far beyond the longest copy (4,095 pixels) and rows that repeat.
        using var image = new PixelImage(1000, 30, PixelLayout.Rgb8);
        var p = image.Pixels.Span;
        for (int y = 0; y < 30; y++)
        {
            for (int x = 0; x < 1000; x++)
            {
                int o = (y * 1000 + x) * 3;
                p[o] = (byte)(y < 10 ? 10 : x % 7 == 0 ? 200 : 30);
                p[o + 1] = (byte)(y / 3);
                p[o + 2] = 99;
            }
        }

        var encoded = ImageEncoder.EncodeWebP(image, Lossless);

        AssertRoundTrips(image, encoded);
        EncodeTests.Dump("long_runs_1000x30.webp", encoded, image);

        var higher = ImageEncoder.EncodeWebP(image, LosslessHigherEffort);
        AssertRoundTrips(image, higher);
        EncodeTests.Dump("long_runs_1000x30.higher.webp", higher, image);
    }

    [Fact]
    public void SideOver16383_IsLimitExceeded()
    {
        using var wide = new PixelImage(16384, 1, PixelLayout.Grey8);
        using var tall = new PixelImage(1, 16384, PixelLayout.Grey8);

        Assert.Equal(ImagingErrorKind.LimitExceeded, Assert.Throws<ImagingException>(() => ImageEncoder.EncodeWebP(wide, Lossless)).Kind);
        Assert.Equal(ImagingErrorKind.LimitExceeded, Assert.Throws<ImagingException>(() => ImageEncoder.EncodeWebP(tall, Lossless)).Kind);
    }

    [Fact]
    public void Side16383_IsEncoded()
    {
        using var image = new PixelImage(16383, 2, PixelLayout.Grey8);
        image.Pixels.Span[16383 + 5] = 9;

        AssertRoundTrips(image, ImageEncoder.EncodeWebP(image, Lossless));
    }

    [Fact]
    public void Container_IsSimpleFormatWithoutMetadata()
    {
        // A source with EXIF (orientation, camera) must not carry it into the output.
        using var source = ImageDecoder.DecodePixels(Fixtures.Load("orientation", "orientation6.png"));

        var encoded = ImageEncoder.EncodeWebP(source, Lossless);

        Assert.True(encoded.AsSpan(0, 4).SequenceEqual("RIFF"u8));
        Assert.Equal(encoded.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(encoded.AsSpan(4)));
        Assert.True(encoded.AsSpan(8, 4).SequenceEqual("WEBP"u8));
        Assert.Equal(0, encoded.Length % 2);
        Assert.Equal(["VP8L"], Chunks(encoded));
        Assert.Equal(-1, encoded.AsSpan().IndexOf("EXIF"u8));
        Assert.Equal(-1, encoded.AsSpan().IndexOf("Exif"u8));
        Assert.Equal(-1, encoded.AsSpan().IndexOf("XMP "u8));
        Assert.Equal(-1, encoded.AsSpan().IndexOf("ICCP"u8));
        using var decoded = ImageDecoder.Decode(encoded);
        Assert.Null(decoded.Exif);
    }

    [Fact]
    public void StreamOverload_WritesTheSameBytes()
    {
        using var source = ImageDecoder.DecodePixels(Fixtures.Load(Folder, "source_palette_16_80x60.png"));
        using var stream = new MemoryStream();

        ImageEncoder.EncodeWebP(source, stream, Lossless);

        Assert.Equal(ImageEncoder.EncodeWebP(source, Lossless), stream.ToArray());
    }

    [Fact]
    public void Options_AreValidated()
    {
        using var image = new PixelImage(4, 4, PixelLayout.Rgb8);

        Assert.Throws<ArgumentOutOfRangeException>(() => ImageEncoder.EncodeWebP(image, new WebPEncodeOptions { Lossless = true, Quality = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => ImageEncoder.EncodeWebP(image, new WebPEncodeOptions { Lossless = true, Quality = 101 }));
        Assert.Throws<ArgumentNullException>(() => ImageEncoder.EncodeWebP(image, (Stream)null!, Lossless));
        Assert.Throws<ArgumentNullException>(() => ImageEncoder.EncodeWebP(null!, Lossless));
        Assert.Equal(80, new WebPEncodeOptions().Quality);
        Assert.False(new WebPEncodeOptions().Lossless);
        Assert.False(new WebPEncodeOptions().HigherEffort);
        image.Dispose();
        Assert.Throws<ObjectDisposedException>(() => ImageEncoder.EncodeWebP(image, Lossless));
    }

    [Fact]
    public void Lossy_Opaque_IsTheSimpleFormatAroundTheVp8Frame()
    {
        using var image = ImageDecoder.DecodePixels(Fixtures.Load("resize", "source_rgb_64x48.png"));

        // The default is libwebp's method 3.
        var file = ImageEncoder.EncodeWebP(image, new WebPEncodeOptions { Quality = 75 });

        using var pooled = TFM.Imaging.WebP.Lossy.Vp8Encoder.Encode(image.Pixels.Span, image.Width, image.Height, 75, method: 3);
        var frame = pooled.Span.ToArray();
        Assert.Equal("VP8 ", System.Text.Encoding.ASCII.GetString(file, 12, 4));
        Assert.Equal(frame.Length, BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(16)));
        Assert.True(file.AsSpan(20, frame.Length).SequenceEqual(frame));
        Assert.Equal(file.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(4)));
        Assert.Equal(file, ImageEncoder.Encode(image, ImageFormat.WebP, 75));

        // HigherEffort is method 4.
        var higher = ImageEncoder.EncodeWebP(image, new WebPEncodeOptions { Quality = 75, HigherEffort = true });
        using var pooledHigher = TFM.Imaging.WebP.Lossy.Vp8Encoder.Encode(image.Pixels.Span, image.Width, image.Height, 75, method: 4);
        Assert.Equal(pooledHigher.Length, BinaryPrimitives.ReadInt32LittleEndian(higher.AsSpan(16)));
        Assert.True(higher.AsSpan(20, pooledHigher.Length).SequenceEqual(pooledHigher.Span));
        Assert.NotEqual(file, higher);
        using var decodedHigher = ImageDecoder.DecodePixels(higher);
        EncodeTests.Dump("webp_lossy_rgb_64x48.higher.webp", higher, decodedHigher);

        using var decoded = ImageDecoder.DecodePixels(file);
        Assert.Equal(PixelLayout.Rgb8, decoded.Layout);
        Assert.Equal((64, 48), (decoded.Width, decoded.Height));
        EncodeTests.Dump("webp_lossy_rgb_64x48.webp", file, decoded);
    }

    [Theory]
    [InlineData(PixelLayout.Grey8)]
    [InlineData(PixelLayout.Rgba8)]
    public void Lossy_OpaqueLayouts_DecodeToTheSameSize(PixelLayout layout)
    {
        using var source = ImageDecoder.DecodePixels(Fixtures.Load("resize", "source_rgb_64x48.png"));
        using var image = source.ConvertTo(layout);

        var file = ImageEncoder.EncodeWebP(image);

        Assert.Equal("VP8 ", System.Text.Encoding.ASCII.GetString(file, 12, 4));
        using var decoded = ImageDecoder.DecodePixels(file);
        Assert.Equal((64, 48), (decoded.Width, decoded.Height));
        Assert.Equal(PixelLayout.Rgb8, decoded.Layout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Lossy_WithAlpha_KeepsTheAlphaExactly(bool higherEffort)
    {
        using var image = ImageDecoder.DecodePixels(Fixtures.Load("resize", "source_rgba_64x48.png"));
        Assert.Equal(PixelLayout.Rgba8, image.Layout);

        var file = ImageEncoder.EncodeWebP(image, new WebPEncodeOptions { Quality = 80, HigherEffort = higherEffort });

        Assert.Equal(["VP8X", "ALPH", "VP8 "], ChunkTags(file));
        Assert.Equal(0x10, file[20]);
        using var decoded = ImageDecoder.DecodePixels(file);
        Assert.Equal(PixelLayout.Rgba8, decoded.Layout);
        var expected = image.Pixels.Span;
        var actual = decoded.Pixels.Span;
        for (int i = 3; i < expected.Length; i += 4)
            Assert.Equal(expected[i], actual[i]);
        EncodeTests.Dump($"webp_lossy_rgba_64x48{(higherEffort ? ".higher" : "")}.webp", file, decoded);
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 4)]
    public void Lossy_WithAlpha_CodesThePlaneAtTheLossyMethod(bool higherEffort, int method)
    {
        // libwebp's alpha effort is its method: the ALPH chunk holds the plane as coded at
        // method 3 (quality 24) by default and at method 4 (quality 32) with HigherEffort.
        using var image = ImageDecoder.DecodePixels(Fixtures.Load(Folder, "source_rgba_alpha_ramp_96x64.png"));
        var plane = new byte[image.Width * image.Height];
        for (int i = 0; i < plane.Length; i++)
            plane[i] = image.Pixels.Span[4 * i + 3];
        using var chunk = WebPAlpha.Encode(plane, image.Width, image.Height, method);

        var file = ImageEncoder.EncodeWebP(image, new WebPEncodeOptions { Quality = 80, HigherEffort = higherEffort });

        // RIFF (12), VP8X (8 + 10), then the ALPH chunk: its header (8) and its payload.
        Assert.Equal("ALPH", System.Text.Encoding.ASCII.GetString(file, 30, 4));
        Assert.Equal(chunk.Written.Length, BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(34)));
        Assert.True(file.AsSpan(38, chunk.Written.Length).SequenceEqual(chunk.Written));
    }

    [Fact]
    public void Lossy_ColourUnderFullTransparency_IsNotKept()
    {
        // As libwebp without its exact option: what alpha 0 hides is flattened, each row of 8x8
        // blocks to the colour at its top left corner. Two fully transparent images that agree
        // in those corners (the 2x2 pixels one chroma sample covers) make the same file.
        using var first = new PixelImage(32, 32, PixelLayout.Rgba8);
        using var second = new PixelImage(32, 32, PixelLayout.Rgba8);
        new Random(4).NextBytes(first.Pixels.Span);
        new Random(5).NextBytes(second.Pixels.Span);
        for (int i = 0; i < 32 * 32; i++)
        {
            if (i % 32 < 2 && i / 32 % 8 < 2)
                first.Pixels.Span.Slice(4 * i, 4).CopyTo(second.Pixels.Span[(4 * i)..]);
            first.Pixels.Span[4 * i + 3] = second.Pixels.Span[4 * i + 3] = 0;
        }

        Assert.NotEqual(first.Pixels.ToArray(), second.Pixels.ToArray());
        Assert.Equal(ImageEncoder.EncodeWebP(first), ImageEncoder.EncodeWebP(second));
    }

    [Fact]
    public void Lossy_NoisyAlpha_FallsBackToRawWhenThatIsSmaller()
    {
        using var image = new PixelImage(32, 32, PixelLayout.Rgba8);
        new Random(3).NextBytes(image.Pixels.Span);

        var file = ImageEncoder.EncodeWebP(image);

        Assert.Equal(["VP8X", "ALPH", "VP8 "], ChunkTags(file));
        using var decoded = ImageDecoder.DecodePixels(file);
        for (int i = 3; i < image.Pixels.Length; i += 4)
            Assert.Equal(image.Pixels.Span[i], decoded.Pixels.Span[i]);
        EncodeTests.Dump("webp_lossy_noise_alpha_32x32.webp", file, decoded);
    }

    private static string[] ChunkTags(byte[] file)
    {
        var tags = new List<string>();
        for (int pos = 12; pos + 8 <= file.Length;)
        {
            int size = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(pos + 4));
            tags.Add(System.Text.Encoding.ASCII.GetString(file, pos, 4));
            pos += 8 + size + (size & 1);
        }

        return [.. tags];
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(1, 3)]
    [InlineData(17, 9)]
    [InlineData(64, 48)]
    [InlineData(257, 31)]
    public void AlphaStream_DecodesThroughTheAlphChunkPath(int width, int height)
    {
        foreach (int method in new[] { 0, 3, 4 })
            AlphaStreamDecodes(width, height, method);
    }

    private static void AlphaStreamDecodes(int width, int height, int method)
    {
        // A ramp with a transparent and an opaque band, then every value once: as many green
        // levels as there are.
        var alpha = new byte[width * height];
        for (int i = 0; i < alpha.Length; i++)
        {
            int x = i % width, y = i / width;
            alpha[i] = (byte)(y < height / 4 ? 0 : y >= height - height / 4 ? 255 : x * 255 / Math.Max(1, width - 1));
        }

        for (int i = 0; i < Math.Min(256, alpha.Length); i++)
            alpha[alpha.Length - 1 - i] = (byte)i;

        using var stream = new MemoryStream();
        int length = Vp8LEncoder.EncodeAlphaStream(alpha, width, height, method, stream);

        Assert.Equal(stream.Length, length);
        var chunk = new byte[1 + length];
        chunk[0] = 1; // VP8L compressed, no filter, no pre-processing.
        stream.ToArray().CopyTo(chunk, 1);
        var decoded = new byte[alpha.Length];
        WebPAlpha.Decode(chunk, width, height, decoded, long.MaxValue);
        Assert.Equal(alpha, decoded);
    }

    [Fact]
    public void AlphaStream_OfAFlatPlaneIsTiny()
    {
        var alpha = new byte[200 * 100];
        alpha.AsSpan().Fill(255);
        using var stream = new MemoryStream();

        int length = Vp8LEncoder.EncodeAlphaStream(alpha, 200, 100, method: 3, stream);

        Assert.True(length < 64, $"{length} bytes for a flat alpha plane.");
    }

    // -------------------------------------------------------------------------------------------

    /// <summary>Decodes with this library and compares with the source in the decoded layout (WebP has no grey).</summary>
    private static void AssertRoundTrips(PixelImage source, byte[] encoded)
    {
        Assert.Equal(ImageFormat.WebP, ImageDecoder.DetectFormat(encoded));
        using var decoded = ImageDecoder.DecodePixels(encoded);
        Assert.Equal((source.Width, source.Height), (decoded.Width, decoded.Height));

        bool sourceHasAlpha = false;
        if (source.Layout == PixelLayout.Rgba8)
        {
            var s = source.Pixels.Span;
            for (int i = 3; i < s.Length && !sourceHasAlpha; i += 4)
                sourceHasAlpha = s[i] != 255;
        }

        Assert.Equal(sourceHasAlpha ? PixelLayout.Rgba8 : PixelLayout.Rgb8, decoded.Layout);
        using var expected = source.ConvertTo(decoded.Layout);
        int at = expected.Pixels.Span.CommonPrefixLength(decoded.Pixels.Span);
        Assert.True(at == expected.Pixels.Length, $"Round trip differs at byte {at} of {expected.Pixels.Length:N0}.");
    }

    private static bool AlphaHint(byte[] webp) => Vp8LDecoder.ReadHeader(webp.AsSpan(20)).AlphaHint;

    private static List<string> Chunks(byte[] webp)
    {
        var list = new List<string>();
        int pos = 12;
        while (pos + 8 <= webp.Length)
        {
            list.Add(System.Text.Encoding.ASCII.GetString(webp, pos, 4));
            int size = BinaryPrimitives.ReadInt32LittleEndian(webp.AsSpan(pos + 4));
            pos += 8 + size + (size & 1);
        }

        Assert.Equal(webp.Length, pos);
        return list;
    }
}
