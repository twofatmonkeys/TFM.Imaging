namespace TFM.Imaging.Tests;

/// <summary>
/// Decoders read untrusted files, so a damaged file must fail with <see cref="ImagingException"/>
/// and nothing else: never an index, overflow or decompression exception, never a hang. This
/// mutates every committed fixture of every format and decodes the result. The mutations are
/// seeded from the fixture's name (<see cref="Fixtures.Seed"/>), so a run is the same every time
/// and a failure can be run again; they do not explore further from run to run.
/// </summary>
public class RobustnessTests
{
    private const int MutationsPerFixture = 300;

    public static TheoryData<string, string> AllFixtures()
    {
        var data = new TheoryData<string, string>();
        foreach (var (folder, file) in Fixtures.All())
            data.Add(folder, file);
        return data;
    }

    [Theory]
    [MemberData(nameof(AllFixtures))]
    public void MutatedFixture_FailsOnlyWithImagingException(string folder, string file)
    {
        var original = Fixtures.Load(folder, file);
        var random = new Random(Fixtures.Seed(folder, file, test: 1));
        var options = new ImageDecodeOptions { MaxPixels = 4_000_000, MaxDecodedBytes = 64L << 20 };

        for (int i = 0; i < MutationsPerFixture; i++)
        {
            var mutated = Mutate(original, random);
            try
            {
                using var image = ImageDecoder.Decode(mutated, options);
            }
            catch (ImagingException)
            {
            }
            catch (Exception other)
            {
                Assert.Fail($"{folder}/{file} mutation {i} threw {other.GetType().Name}: {other.Message}");
            }
        }
    }

    private static readonly RenderOptions Thumbnail = new()
    {
        Resize = new ResizeOptions { Width = 16, Height = 16 },
        Decode = new ImageDecodeOptions { MaxPixels = 4_000_000, MaxDecodedBytes = 64L << 20 }
    };

    /// <summary>
    /// The same mutations through the header reader, the metadata reader and rewriter, the
    /// working-pixel path and the renderer, which add their own parsing (Identify, ReadMetadata,
    /// MetadataRewriter), buffers (DecodePixels) and reduced decoding (Render).
    /// </summary>
    [Theory]
    [MemberData(nameof(AllFixtures))]
    public void MutatedFixture_IdentifyAndDecodePixels_FailOnlyWithImagingException(string folder, string file)
    {
        var original = Fixtures.Load(folder, file);
        var random = new Random(Fixtures.Seed(folder, file, test: 2));
        var options = new ImageDecodeOptions { MaxPixels = 4_000_000, MaxDecodedBytes = 64L << 20 };

        for (int i = 0; i < MutationsPerFixture; i++)
        {
            var mutated = Mutate(original, random);
            try
            {
                ImageDecoder.TryIdentify(mutated, out _);
                if (ImageDecoder.TryReadMetadata(mutated, out var metadata))
                    Rewrite(mutated, metadata, i);
                if (i % 2 == 0)
                {
                    using var pixels = ImageDecoder.DecodePixels(mutated, options);
                    using var upright = pixels.Orient();
                }
                else
                {
                    ImageRenderer.Render(mutated, Thumbnail);
                }
            }
            catch (ImagingException)
            {
            }
            catch (Exception other)
            {
                Assert.Fail($"{folder}/{file} mutation {i} threw {other.GetType().Name}: {other.Message}");
            }
        }
    }

    /// <summary>
    /// The rewriter walks the same damaged containers and writes them out again; like every other
    /// entry point it may refuse a file, but only with an <see cref="ImagingException"/>.
    /// </summary>
    private static void Rewrite(byte[] mutated, ImageMetadata metadata, int round)
    {
        try
        {
            switch (round % 3)
            {
                case 0: MetadataRewriter.Strip(mutated); break;
                case 1: MetadataRewriter.Strip(mutated, MetadataKinds.Gps); break;
                default: MetadataRewriter.Rewrite(mutated, metadata); break;
            }
        }
        catch (ImagingException)
        {
        }
    }

    private static byte[] Mutate(byte[] original, Random random)
    {
        // An empty file has nothing to flip or truncate; decoding it as it is still has to fail cleanly.
        if (original.Length == 0)
            return original;

        switch (random.Next(4))
        {
            case 0:
                return original[..random.Next(original.Length)];
            case 1:
            {
                var copy = (byte[])original.Clone();
                int flips = 1 + random.Next(8);
                for (int f = 0; f < flips; f++)
                    copy[random.Next(copy.Length)] ^= (byte)(1 << random.Next(8));
                return copy;
            }
            case 2:
            {
                var copy = (byte[])original.Clone();
                int at = random.Next(copy.Length);
                int run = Math.Min(copy.Length - at, 1 + random.Next(16));
                random.NextBytes(copy.AsSpan(at, run));
                return copy;
            }
            default:
            {
                var copy = (byte[])original.Clone();
                int at = random.Next(Math.Max(1, copy.Length - 4));
                copy[at] = 0xFF;
                if (at + 1 < copy.Length)
                    copy[at + 1] = (byte)random.Next(256);
                return copy;
            }
        }
    }
}
