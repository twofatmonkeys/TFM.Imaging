using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using TFM.Imaging.WebP.Lossy;

namespace TFM.Imaging.Tests;

/// <summary>
/// The VP8 (lossy WebP) bitstream decoder against libwebp: every fixture must decode to exactly the
/// RGB that libwebp's default decoding produces (see tests/fixtures/generate_webp_lossy.py).
/// </summary>
public class Vp8Tests
{
    private const string Folder = "webp-lossy";
    private const int MutationsPerFixture = 400;

    public static TheoryData<string> Files => Fixtures.Files(Folder);

    public static TheoryData<string> DecodableFiles()
    {
        var data = new TheoryData<string>();
        foreach (var (file, entry) in Fixtures.Manifest(Folder).OrderBy(e => e.Key))
        {
            if (entry.GetProperty("outcome").GetString() == "decoded")
                data.Add(file);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void Fixture_DecodesExactlyAsLibwebp(string file)
    {
        var expect = Fixtures.Manifest(Folder)[file];
        var data = Fixtures.Load(Folder, file);
        string outcome = expect.GetProperty("outcome").GetString()!;

        if (outcome != "decoded")
        {
            var error = Assert.Throws<ImagingException>(() => Decode(data));
            Assert.Equal(outcome == "unsupported" ? ImagingErrorKind.Unsupported : ImagingErrorKind.Corrupt, error.Kind);
            Assert.Equal(ImageFormat.WebP, error.Format);
            return;
        }

        var (width, height) = Vp8Decoder.ReadSize(data);
        Assert.Equal(expect.GetProperty("width").GetInt32(), width);
        Assert.Equal(expect.GetProperty("height").GetInt32(), height);

        var rgb = new byte[width * height * 3];
        Vp8Decoder.DecodeRgb(data, rgb);
        AssertSameAsExpected(expect, rgb, width);

        // The scalar kernels, which hardware without vector support uses, must give the same.
        var scalar = new byte[width * height * 3];
        Vp8Decoder.DecodeRgb(data, scalar, vectorised: false);
        AssertSameAsExpected(expect, scalar, width);
    }

    [Fact]
    public void TokenPartitions_AreOnlyLayout_SoEveryCountDecodesTheSame()
    {
        var manifest = Fixtures.Manifest(Folder);
        string single = manifest["photo_128x136_q75_m4.vp8"].GetProperty("sha256").GetString()!;
        foreach (var file in new[] { "partitions_2.vp8", "partitions_4.vp8", "partitions_8.vp8" })
        {
            Assert.Equal(single, manifest[file].GetProperty("sha256").GetString());
            var data = Fixtures.Load(Folder, file);
            var rgb = new byte[128 * 136 * 3];
            Vp8Decoder.DecodeRgb(data, rgb);
            Assert.Equal(single, Convert.ToHexString(SHA256.HashData(rgb)).ToLowerInvariant());
        }
    }

    [Fact]
    public void Fixtures_CoverTheBitstreamFeatures()
    {
        var features = Fixtures.Manifest(Folder).Values
            .Where(e => e.GetProperty("outcome").GetString() == "decoded")
            .Select(e => e.GetProperty("features"))
            .ToList();

        IEnumerable<string> Strings(string name) => features.Select(f => f.GetProperty(name).GetString()!);
        IEnumerable<int> Ints(string name) => features.Select(f => f.GetProperty(name).GetInt32());
        IEnumerable<int> Lists(string name) => features.SelectMany(f => f.GetProperty(name).EnumerateArray().Select(v => v.GetInt32()));

        Assert.Equal(new[] { "none", "normal", "simple" }, Strings("filter").Distinct().Order());
        Assert.Equal(new[] { 1, 2, 4, 8 }, Ints("partitions").Distinct().Order());
        Assert.Equal(new[] { "absolute", "delta", "none" }, Strings("segmentData").Distinct().Order());
        Assert.Contains(features, f => f.GetProperty("segmentMap").GetBoolean());
        Assert.Contains(features, f => f.GetProperty("loopFilterDeltas").GetBoolean());
        Assert.Contains(Ints("sharpness"), s => s is > 0 and <= 4);
        Assert.Contains(Ints("sharpness"), s => s > 4);
        Assert.Contains(features, f => f.GetProperty("quantizerDeltas").EnumerateArray().Take(3).Any(v => v.GetInt32() != 0));
        Assert.Contains(Ints("skippedI16"), n => n > 0);
        Assert.Contains(Ints("skippedI4"), n => n > 0);
        Assert.Equal(Enumerable.Range(0, 10), Lists("i4Modes").Distinct().Order());
        Assert.Equal(Enumerable.Range(0, 4), Lists("i16Modes").Distinct().Order());
        Assert.Equal(Enumerable.Range(0, 4), Lists("uvModes").Distinct().Order());

        var sizes = Fixtures.Manifest(Folder).Values
            .Where(e => e.GetProperty("outcome").GetString() == "decoded")
            .Select(e => (W: e.GetProperty("width").GetInt32(), H: e.GetProperty("height").GetInt32()))
            .ToList();
        Assert.Contains((1, 1), sizes);
        Assert.Contains(sizes, s => s.W % 16 != 0 && s.H % 16 != 0 && s.W % 2 == 1 && s.H % 2 == 1);
        Assert.Contains(sizes, s => s.W % 2 == 0 && s.H % 2 == 0 && s.W % 16 != 0);
    }

    [Fact]
    public void ReadSize_ReportsTheFrameSize()
    {
        Assert.Equal((17, 9), Vp8Decoder.ReadSize(Fixtures.Load(Folder, "photo_17x9_q75_m4.vp8")));
        Assert.Equal((1, 1), Vp8Decoder.ReadSize(Fixtures.Load(Folder, "photo_1x1_q75_m4.vp8")));
        Assert.Equal((255, 17), Vp8Decoder.ReadSize(Fixtures.Load(Folder, "photo_255x17_q75_m2.vp8")));
    }

    [Fact]
    public void ReadSize_IgnoresTheScalingBits()
    {
        var data = Fixtures.Load(Folder, "photo_17x9_q75_m4.vp8");
        data[7] |= 0xC0;
        data[9] |= 0x40;
        Assert.Equal((17, 9), Vp8Decoder.ReadSize(data));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(9)]
    public void ReadSize_OfATruncatedHeader_IsCorrupt(int length)
    {
        var data = Fixtures.Load(Folder, "photo_17x9_q75_m4.vp8")[..length];
        var error = Assert.Throws<ImagingException>(() => Vp8Decoder.ReadSize(data));
        Assert.Equal(ImagingErrorKind.Corrupt, error.Kind);
        Assert.Equal(ImageFormat.WebP, error.Format);
    }

    [Fact]
    public void ReadSize_OfAnInterFrame_IsUnsupported()
    {
        var data = Fixtures.Load(Folder, "photo_17x9_q75_m4.vp8");
        data[0] |= 1;
        Assert.Equal(ImagingErrorKind.Unsupported, Assert.Throws<ImagingException>(() => Vp8Decoder.ReadSize(data)).Kind);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void DecodeRgb_WithTheWrongBufferSize_IsAProgrammingError(int delta)
    {
        var data = Fixtures.Load(Folder, "photo_17x9_q75_m4.vp8");
        Assert.Throws<ArgumentException>(() => Vp8Decoder.DecodeRgb(data, new byte[17 * 9 * 3 + delta]));
    }

    [Fact]
    public void DecodeRgb_DoesNotDependOnWhatPooledBuffersHeldBefore()
    {
        // Rented arrays come back with old contents. Filling the pool's buckets with a pattern and
        // decoding again shows the decoder never reads a sample it has not written.
        var data = Fixtures.Load(Folder, "combined_simple_segments_partitions.vp8");
        var expect = Fixtures.Manifest(Folder)["combined_simple_segments_partitions.vp8"];
        for (int round = 0; round < 2; round++)
        {
            PoisonSharedPools((byte)(round == 0 ? 0x00 : 0xFF));
            var rgb = new byte[128 * 136 * 3];
            Vp8Decoder.DecodeRgb(data, rgb);
            AssertSameAsExpected(expect, rgb, 128);
        }
    }

    /// <summary>
    /// Damaged bitstreams must fail with <see cref="ImagingException"/> and nothing else, and never
    /// hang. RobustnessTests cannot reach this decoder (a bare VP8 payload is not a recognised file),
    /// so this does the same for <see cref="Vp8Decoder"/> directly, with extra weight on the
    /// header bytes where the structure is.
    /// </summary>
    [Theory]
    [MemberData(nameof(DecodableFiles))]
    public void MutatedBitstream_FailsOnlyWithImagingException(string file)
    {
        var original = Fixtures.Load(Folder, file);
        var random = new Random(HashCode.Combine(file.Length, original.Length, original[^1]));

        for (int i = 0; i < MutationsPerFixture; i++)
        {
            var mutated = Mutate(original, random);
            try
            {
                var (width, height) = Vp8Decoder.ReadSize(mutated);
                // A mutated size can ask for up to 800 MB of output, which is the caller's to
                // limit (ImageDecodeOptions), so such a mutation only exercises the header.
                if ((long)width * height > 1 << 21)
                    continue;
                Vp8Decoder.DecodeRgb(mutated, new byte[width * height * 3], vectorised: i % 2 == 0);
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

    private static byte[] Mutate(byte[] original, Random random)
    {
        var copy = (byte[])original.Clone();
        // Half the time aim at the frame header and the start of partition 0, where every bit
        // changes the structure; otherwise anywhere.
        int span = random.Next(2) == 0 ? Math.Min(copy.Length, 40) : copy.Length;
        switch (random.Next(4))
        {
            case 0:
                return original[..random.Next(original.Length)];
            case 1:
                for (int f = 1 + random.Next(4); f > 0; f--)
                    copy[random.Next(span)] ^= (byte)(1 << random.Next(8));
                return copy;
            case 2:
            {
                int at = random.Next(span);
                random.NextBytes(copy.AsSpan(at, Math.Min(copy.Length - at, 1 + random.Next(16))));
                return copy;
            }
            default:
            {
                // Keep the frame tag and start code valid so the mutation reaches the bool decoder.
                int at = 10 + random.Next(Math.Max(1, copy.Length - 10));
                if (at < copy.Length)
                    copy[at] = (byte)random.Next(256);
                return copy;
            }
        }
    }

    private static void Decode(byte[] data)
    {
        var (width, height) = Vp8Decoder.ReadSize(data);
        Vp8Decoder.DecodeRgb(data, new byte[width * height * 3]);
    }

    private static void AssertSameAsExpected(JsonElement expect, byte[] rgb, int width)
    {
        using var gz = new GZipStream(File.OpenRead(Path.Combine(Fixtures.Root, Folder, expect.GetProperty("expected").GetString()!)), CompressionMode.Decompress);
        using var expected = new MemoryStream();
        gz.CopyTo(expected);
        var want = expected.ToArray();
        Assert.Equal(want.Length, rgb.Length);

        if (want.AsSpan().SequenceEqual(rgb))
            return;

        int max = 0, differing = 0, first = -1;
        long total = 0;
        for (int i = 0; i < want.Length; i++)
        {
            int d = Math.Abs(want[i] - rgb[i]);
            if (d == 0)
                continue;
            if (first < 0)
                first = i;
            differing++;
            total += d;
            max = Math.Max(max, d);
        }

        int pixel = first / 3;
        Assert.Fail($"{differing} of {want.Length} samples differ from libwebp, max {max}, mean {(double)total / want.Length:F4}; " +
                    $"first at x={pixel % width} y={pixel / width}");
    }

    private static void PoisonSharedPools(byte value)
    {
        var bytes = new List<byte[]>();
        var shorts = new List<short[]>();
        for (int size = 16; size <= 1 << 20; size *= 2)
        {
            for (int n = 0; n < 4; n++)
            {
                var b = ArrayPool<byte>.Shared.Rent(size);
                b.AsSpan().Fill(value);
                bytes.Add(b);
                var s = ArrayPool<short>.Shared.Rent(size);
                s.AsSpan().Fill((short)(value * 0x0101));
                shorts.Add(s);
            }
        }

        foreach (var b in bytes)
            ArrayPool<byte>.Shared.Return(b);
        foreach (var s in shorts)
            ArrayPool<short>.Shared.Return(s);
    }
}
