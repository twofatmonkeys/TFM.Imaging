using System.Security.Cryptography;
using TFM.Imaging.WebP.Lossy;
using Xunit.Abstractions;

namespace TFM.Imaging.Tests;

/// <summary>
/// The VP8 (lossy WebP) encoder, a port of libwebp's at methods 3 (the default effort) and 4
/// (<see cref="WebPEncodeOptions.HigherEffort"/>): its frames are decoded with the bit exact
/// <see cref="Vp8Decoder"/> and held to libwebp's own size and quality at the same method on the
/// same sources (tests/fixtures/generate_webp_lossy_encode_refs.py). Sources with transparency go
/// through the public API, since the alpha plane shapes the frame and has a chunk of its own.
/// </summary>
/// <remarks>
/// What is asserted exactly and what is not: the ALPH chunk must hash to libwebp's (it is integer
/// arithmetic throughout); a frame is held to libwebp's size (+15%) and PSNR (-0.5 dB), because
/// its quantisers go through a double precision pow(), and the tests write to their output
/// whether it is libwebp's byte for byte; where it is, the whole file must be libwebp's too, bar
/// the 'VP8 ' size field, which libwebp makes count the pad byte of an odd frame.
/// </remarks>
public class Vp8EncoderTests(ITestOutputHelper output)
{
    private const string Folder = "webp-lossy-encode";

    private const int DefaultMethod = 3;
    private const int HigherEffortMethod = 4;

    /// <summary>The manifest's list of libwebp's results at a method: "references" is method 4's.</summary>
    private static string ReferenceList(int method) => method == HigherEffortMethod ? "references" : "defaultReferences";

    public static TheoryData<string, int, int> References() => References(alpha: false);

    public static TheoryData<string, int, int> AlphaReferences() => References(alpha: true);

    private static TheoryData<string, int, int> References(bool alpha)
    {
        var data = new TheoryData<string, int, int>();
        foreach (var (file, entry) in Fixtures.Manifest(Folder).OrderBy(e => e.Key))
        {
            if (entry.TryGetProperty("alpha", out _) != alpha)
                continue;
            foreach (int method in new[] { DefaultMethod, HigherEffortMethod })
            {
                foreach (var reference in entry.GetProperty(ReferenceList(method)).EnumerateArray())
                    data.Add(file, reference.GetProperty("quality").GetInt32(), method);
            }
        }

        return data;
    }

    /// <summary>The frame as an array: the encoder hands it over in a pooled buffer.</summary>
    private static byte[] EncodeFrame(ReadOnlySpan<byte> rgb, int width, int height, int quality, int method = DefaultMethod)
    {
        using var frame = Vp8Encoder.Encode(rgb, width, height, quality, method);
        return frame.Span.ToArray();
    }

    /// <summary>
    /// Size is the frame's length against the size field of libwebp's 'VP8 ' chunk (which counts a
    /// pad byte for an odd frame); PSNR is over the RGB of each frame's decoding against the source.
    /// </summary>
    [Theory]
    [MemberData(nameof(References))]
    public void Encode_IsAsSmallAndAsGoodAsLibwebp(string file, int quality, int method)
    {
        var entry = Fixtures.Manifest(Folder)[file];
        var reference = entry.GetProperty(ReferenceList(method)).EnumerateArray().Single(r => r.GetProperty("quality").GetInt32() == quality);
        using var source = ImageDecoder.DecodePixels(Fixtures.Load(Folder, file));
        Assert.Equal(PixelLayout.Rgb8, source.Layout);

        var vp8 = EncodeFrame(source.Pixels.Span, source.Width, source.Height, quality, method);
        var decoded = DecodeAndDump($"{Path.GetFileNameWithoutExtension(file)}_q{quality}_m{method}", vp8, source.Width, source.Height);

        double psnr = Psnr(source.Pixels.Span, decoded);
        int referenceSize = reference.GetProperty("size").GetInt32();
        double referencePsnr = reference.GetProperty("psnr").GetDouble();
        bool identical = Sha256(Padded(vp8)) == reference.GetProperty("sha256").GetString();
        output.WriteLine($"{file} q{quality} method {method}: {vp8.Length} bytes against {referenceSize} ({100.0 * vp8.Length / referenceSize - 100:+0.0;-0.0}%), " +
            $"{psnr:F3} dB against {referencePsnr:F3} dB; {(identical ? "identical to" : "differs from")} libwebp's frame");

        Assert.True(psnr >= referencePsnr - 0.5, $"PSNR {psnr:F3} dB, libwebp {referencePsnr:F3} dB.");
        Assert.True(vp8.Length <= referenceSize * 1.15, $"{vp8.Length} bytes, libwebp {referenceSize}.");
    }

    /// <summary>
    /// A source with transparency, through the public API at each effort. Exact: the ALPH chunk
    /// (libwebp's filter choice and stream), and the whole file when the frame is libwebp's.
    /// Bounded: the frame's size and the PSNR of the pixels that show.
    /// </summary>
    [Theory]
    [MemberData(nameof(AlphaReferences))]
    public void WithAlpha_IsWhatLibwebpWrites(string file, int quality, int method)
    {
        var entry = Fixtures.Manifest(Folder)[file];
        var reference = entry.GetProperty(ReferenceList(method)).EnumerateArray().Single(r => r.GetProperty("quality").GetInt32() == quality);
        using var source = ImageDecoder.DecodePixels(Fixtures.Load(Folder, file));
        Assert.Equal(PixelLayout.Rgba8, source.Layout);

        byte[] webp = ImageEncoder.EncodeWebP(source, new WebPEncodeOptions { Quality = quality, HigherEffort = method == HigherEffortMethod });

        var chunks = Chunks(webp);
        Assert.Equal(["VP8X", "ALPH", "VP8 "], chunks.Select(c => c.Tag));
        var (alph, vp8) = (chunks[1].Data, chunks[2].Data);

        // Exact: the alpha chunk, header byte and all.
        Assert.Equal(reference.GetProperty("alphaFilter").GetInt32(), WebP.WebPAlpha.FilterOf(alph));
        Assert.Equal(reference.GetProperty("alphaCompression").GetInt32(), WebP.WebPAlpha.CompressionOf(alph));
        Assert.Equal(reference.GetProperty("alphaSize").GetInt32(), alph.Length);
        Assert.Equal(reference.GetProperty("alphaSha256").GetString(), Sha256(alph));

        using var decoded = ImageDecoder.DecodePixels(webp);
        EncodeTests.Dump($"webp_lossy_{Path.GetFileNameWithoutExtension(file)}_q{quality}_m{method}.webp", webp, decoded);
        var wanted = source.Pixels.Span;
        var got = decoded.Pixels.Span;
        double sse = 0;
        int samples = 0;
        for (int i = 0; i < wanted.Length; i += 4)
        {
            Assert.Equal(wanted[i + 3], got[i + 3]);
            if (wanted[i + 3] == 0)
                continue;
            for (int c = 0; c < 3; c++, samples++)
                sse += (wanted[i + c] - got[i + c]) * (wanted[i + c] - got[i + c]);
        }

        double psnr = sse == 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 * samples / sse);
        int referenceSize = reference.GetProperty("size").GetInt32();
        double referencePsnr = reference.GetProperty("psnr").GetDouble();
        bool identical = Sha256(Padded(vp8)) == reference.GetProperty("sha256").GetString();
        output.WriteLine($"{file} q{quality} method {method}: frame {vp8.Length} bytes against {referenceSize}, " +
            $"{psnr:F3} dB over the visible pixels against {referencePsnr:F3} dB; {(identical ? "identical to" : "differs from")} libwebp's frame");

        // Bounded: the frame.
        Assert.True(psnr >= referencePsnr - 0.5, $"PSNR {psnr:F3} dB, libwebp {referencePsnr:F3} dB.");
        Assert.True(vp8.Length <= referenceSize * 1.15, $"{vp8.Length} bytes, libwebp {referenceSize}.");

        // Exact when the frame is: everything around it, once the frame's size field counts its
        // pad byte as libwebp's does.
        if (identical)
        {
            int sizeAt = webp.Length - Padded(vp8).Length - 4;
            BitConverter.TryWriteBytes(webp.AsSpan(sizeAt), Padded(vp8).Length);
            Assert.Equal(reference.GetProperty("fileSize").GetInt32(), webp.Length);
            Assert.Equal(reference.GetProperty("fileSha256").GetString(), Sha256(webp));
        }
    }

    [Fact]
    public void AlphaReferences_CoverEveryFilterCompressedAndRaw()
    {
        var kept = Fixtures.Manifest(Folder).Values.Where(e => e.TryGetProperty("alpha", out _))
            .SelectMany(e => e.GetProperty("references").EnumerateArray().Concat(e.GetProperty("defaultReferences").EnumerateArray()))
            .Select(r => (Filter: r.GetProperty("alphaFilter").GetInt32(), Compression: r.GetProperty("alphaCompression").GetInt32()))
            .ToHashSet();

        Assert.Equal([0, 1, 2, 3], kept.Select(k => k.Filter).Distinct().Order());
        Assert.Equal([0, 1], kept.Select(k => k.Compression).Distinct().Order());
    }

    [Fact]
    public void WithAlpha_TransparentAreasCostLessThanTheColourUnderThem()
    {
        // Noise under a transparent half: flattened before coding, as libwebp does unless told
        // to be exact, so the frame is much smaller than the same pixels made opaque.
        using var image = new PixelImage(64, 64, PixelLayout.Rgba8);
        var pixels = image.Pixels.Span;
        new Random(12).NextBytes(pixels);
        for (int i = 0; i < 64 * 64; i++)
            pixels[4 * i + 3] = (byte)(i % 64 < 32 ? 0 : 255);
        using var opaque = image.ConvertTo(PixelLayout.Rgb8);
        opaque.Pixels.Span.Clear();
        for (int i = 0; i < 64 * 64; i++)
            pixels.Slice(4 * i, 3).CopyTo(opaque.Pixels.Span[(3 * i)..]);

        int withAlpha = Chunks(ImageEncoder.EncodeWebP(image))[2].Data.Length;
        int withoutAlpha = Chunks(ImageEncoder.EncodeWebP(opaque))[0].Data.Length;

        Assert.True(withAlpha < withoutAlpha * 0.65, $"{withAlpha} bytes with the left half transparent, {withoutAlpha} opaque.");
    }

    public static TheoryData<string, int, int, int> EdgeCases() => new()
    {
        { "photo", 1, 1, 75 },
        { "photo", 16, 16, 75 },
        { "photo", 17, 9, 75 },
        { "photo", 15, 33, 75 },
        { "photo", 33, 17, 75 },
        { "photo", 100, 70, 1 },
        { "photo", 100, 70, 100 },
        { "photo", 100, 70, 99 },
        { "black", 40, 24, 75 },
        { "white", 40, 24, 75 },
        { "black", 1, 1, 1 },
        { "white", 17, 9, 100 },
        { "photo", 16383, 1, 50 },
        { "photo", 1, 300, 90 },
    };

    [Theory]
    [MemberData(nameof(EdgeCases))]
    public void Encode_EdgeCases_DecodeToTheSize(string content, int width, int height, int quality)
    {
        var rgb = content switch
        {
            "black" => new byte[width * height * 3],
            "white" => Enumerable.Repeat((byte)255, width * height * 3).ToArray(),
            _ => PhotoRgb(width, height, seed: width * 7 + height),
        };

        foreach (int method in new[] { DefaultMethod, HigherEffortMethod })
        {
            var vp8 = EncodeFrame(rgb, width, height, quality, method);
            Assert.Equal((width, height), Vp8Decoder.ReadSize(vp8));
            var decoded = DecodeAndDump($"edge_{content}_{width}x{height}_q{quality}_m{method}", vp8, width, height);

            double psnr = Psnr(rgb, decoded);
            output.WriteLine($"{content} {width}x{height} q{quality} method {method}: {vp8.Length} bytes, {psnr:F2} dB");
            if (content != "photo")
            {
                // Flat black and white survive the colour conversion and quantisation within a level.
                Assert.True(psnr > 45, $"PSNR {psnr:F2} dB on flat {content} at method {method}.");
            }
        }
    }

    [Fact]
    public void Encode_Method_ChangesOnlyTheModeDecisions()
    {
        // Methods 3 and 4 differ in how much texture distortion weighs when modes are chosen:
        // the frames differ, but the quantisers, and so the size and fidelity, stay close.
        var rgb = PhotoRgb(160, 120, seed: 9);
        var lower = EncodeFrame(rgb, 160, 120, 75, DefaultMethod);
        var higher = EncodeFrame(rgb, 160, 120, 75, HigherEffortMethod);

        Assert.NotEqual(lower, higher);
        Assert.InRange((double)lower.Length / higher.Length, 0.9, 1.1);
        Assert.InRange(Psnr(rgb, Decode(lower, 160, 120)) - Psnr(rgb, Decode(higher, 160, 120)), -0.5, 0.5);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(6)]
    public void Encode_MethodNotPorted_Throws(int method)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => EncodeFrame(new byte[3], 1, 1, 75, method));
    }

    [Fact]
    public void Encode_QualityRaisesFidelityAndSize()
    {
        var rgb = Smooth(96, 64);
        var low = EncodeFrame(rgb, 96, 64, 10);
        var high = EncodeFrame(rgb, 96, 64, 95);
        double psnrLow = Psnr(rgb, Decode(low, 96, 64));
        double psnrHigh = Psnr(rgb, Decode(high, 96, 64));
        Assert.True(high.Length > low.Length);
        Assert.True(psnrHigh > psnrLow + 5, $"{psnrHigh:F2} dB at q95, {psnrLow:F2} dB at q10.");
        Assert.True(psnrHigh > 38, $"{psnrHigh:F2} dB at q95 on a smooth image.");
    }

    [Fact]
    public void Encode_IsDeterministic()
    {
        var rgb = PhotoRgb(70, 50, seed: 5);
        Assert.Equal(EncodeFrame(rgb, 70, 50, 80), EncodeFrame(rgb, 70, 50, 80));
    }

    [Theory]
    [InlineData(16384, 1)]
    [InlineData(1, 16384)]
    [InlineData(20000, 20000)]
    public void Encode_AboveTheVp8Limit_ThrowsLimitExceeded(int width, int height)
    {
        // The size is checked before the buffer, so no pixels are needed.
        var error = Assert.Throws<ImagingException>(() => EncodeFrame([], width, height, 75));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
        Assert.Equal(ImageFormat.WebP, error.Format);
    }

    [Theory]
    [InlineData(0, 1, 75)]
    [InlineData(1, 0, 75)]
    [InlineData(1, 1, 0)]
    [InlineData(1, 1, 101)]
    public void Encode_InvalidArguments_Throw(int width, int height, int quality)
    {
        Assert.ThrowsAny<ArgumentException>(() => EncodeFrame(new byte[3], width, height, quality));
    }

    [Fact]
    public void Encode_WrongBufferLength_Throws()
    {
        Assert.Throws<ArgumentException>(() => EncodeFrame(new byte[10], 2, 2, 75));
    }

    // ---------------------------------------------------------------- helpers

    private static byte[] Decode(byte[] vp8, int width, int height)
    {
        var rgb = new byte[width * height * 3];
        Vp8Decoder.DecodeRgb(vp8, rgb);
        return rgb;
    }

    /// <summary>
    /// Decodes a frame with the bit exact VP8 decoder and, with TFM_IMAGING_ENCODE_DUMP set to a
    /// folder, writes it as a simple WebP file beside the RGB this decoder gave, for
    /// tests/fixtures/verify_encoded.py to check that libwebp decodes it to exactly the same.
    /// </summary>
    private static byte[] DecodeAndDump(string name, byte[] vp8, int width, int height)
    {
        var rgb = Decode(vp8, width, height);
        string? folder = Environment.GetEnvironmentVariable("TFM_IMAGING_ENCODE_DUMP");
        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
            string file = $"vp8_{name}.webp";
            File.WriteAllBytes(Path.Combine(folder, file), Riff(vp8));
            File.WriteAllBytes(Path.Combine(folder, $"{file}.Rgb8.{width}x{height}.raw"), rgb);
        }

        return rgb;
    }

    /// <summary>The chunks of a WebP file: tag and payload, without the pad byte.</summary>
    private static List<(string Tag, byte[] Data)> Chunks(byte[] webp)
    {
        var chunks = new List<(string, byte[])>();
        for (int pos = 12; pos + 8 <= webp.Length;)
        {
            int size = BitConverter.ToInt32(webp, pos + 4);
            chunks.Add((System.Text.Encoding.ASCII.GetString(webp, pos, 4), webp.AsSpan(pos + 8, size).ToArray()));
            pos += 8 + size + (size & 1);
        }

        return chunks;
    }

    private static byte[] Padded(byte[] vp8) => (vp8.Length & 1) == 0 ? vp8 : [.. vp8, 0];

    /// <summary>A simple format WebP file: the RIFF header and one 'VP8 ' chunk.</summary>
    private static byte[] Riff(byte[] vp8)
    {
        var chunk = Padded(vp8);
        var file = new byte[20 + chunk.Length];
        "RIFF"u8.CopyTo(file);
        BitConverter.TryWriteBytes(file.AsSpan(4), 12 + chunk.Length);
        "WEBPVP8 "u8.CopyTo(file.AsSpan(8));
        BitConverter.TryWriteBytes(file.AsSpan(16), vp8.Length);
        chunk.CopyTo(file, 20);
        return file;
    }

    private static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    internal static double Psnr(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        Assert.Equal(a.Length, b.Length);
        double sse = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = a[i] - b[i];
            sse += d * d;
        }

        return sse == 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 * a.Length / sse);
    }

    /// <summary>tests/fixtures/common.py photo_rgb: gradients, mild noise and a few hard edges.</summary>
    internal static byte[] PhotoRgb(int width, int height, int seed)
    {
        uint state = (uint)seed;
        var output = new byte[width * height * 3];
        int i = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                state = 1664525 * state + 1013904223;
                int n = (int)(state >> 24) >> 4;
                int edge = (x / Math.Max(1, width / 5) + y / Math.Max(1, height / 4)) % 2 != 0 ? 64 : 0;
                output[i] = (byte)(x * 255 / Math.Max(1, width - 1) + n);
                output[i + 1] = (byte)(y * 255 / Math.Max(1, height - 1) + edge);
                output[i + 2] = (byte)((x + y) * 128 / Math.Max(1, width + height) + 64 + (n >> 1));
                i += 3;
            }
        }

        return output;
    }

    private static byte[] Smooth(int width, int height)
    {
        var output = new byte[width * height * 3];
        for (int y = 0, i = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++, i += 3)
            {
                output[i] = (byte)(128 + 100 * Math.Sin(x / 9.0));
                output[i + 1] = (byte)(128 + 100 * Math.Cos(y / 7.0));
                output[i + 2] = (byte)((x + y) * 255 / (width + height));
            }
        }

        return output;
    }
}
