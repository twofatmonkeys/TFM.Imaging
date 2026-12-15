using TFM.Imaging.WebP.Lossy;

namespace TFM.Imaging.Tests;

/// <summary>
/// The vector loop filters must change exactly the samples the scalar ones (libwebp's C code)
/// change, to exactly the same values, whatever the samples and thresholds.
/// </summary>
public class Vp8LoopFilterTests
{
    private const int Stride = 40;
    private const int Rows = 28;

    // The filtered block's top-left sample: far enough in for the four taps above and to the left.
    private const int Origin = 6 * Stride + 8;

    private delegate void LumaFilter(Span<byte> p, int o, int stride, int thresh, int ithresh, int hevThresh);

    private delegate void ChromaFilter(Span<byte> u, Span<byte> v, int o, int stride, int thresh, int ithresh, int hevThresh);

    public static TheoryData<string> LumaFilters => new() { "VFilter16", "HFilter16", "VFilter16Inner", "HFilter16Inner" };

    public static TheoryData<string> ChromaFilters => new() { "VFilter8", "HFilter8", "VFilter8Inner", "HFilter8Inner" };

    [Theory]
    [MemberData(nameof(LumaFilters))]
    public void LumaFilter_VectorMatchesScalar(string name)
    {
        (LumaFilter scalar, LumaFilter vector) = name switch
        {
            "VFilter16" => ((LumaFilter)Vp8Dsp.VFilter16, (LumaFilter)Vp8LoopFilterVector.VFilter16),
            "HFilter16" => (Vp8Dsp.HFilter16, Vp8LoopFilterVector.HFilter16),
            "VFilter16Inner" => (Vp8Dsp.VFilter16Inner, Vp8LoopFilterVector.VFilter16Inner),
            _ => (Vp8Dsp.HFilter16Inner, Vp8LoopFilterVector.HFilter16Inner)
        };

        var random = new Random(name.Length * 7 + name[0]);
        int changedRuns = 0;
        for (int round = 0; round < 4000; round++)
        {
            var samples = Samples(random);
            var (thresh, ithresh, hevThresh) = Thresholds(random);

            var expected = (byte[])samples.Clone();
            scalar(expected, Origin, Stride, thresh, ithresh, hevThresh);
            var actual = (byte[])samples.Clone();
            vector(actual, Origin, Stride, thresh, ithresh, hevThresh);

            Assert.True(expected.AsSpan().SequenceEqual(actual), $"{name} round {round}: thresh {thresh}, ithresh {ithresh}, hev {hevThresh}");
            if (!expected.AsSpan().SequenceEqual(samples))
                changedRuns++;
        }

        // The inputs must actually exercise the filters, not only the "leave alone" outcome.
        Assert.InRange(changedRuns, 1000, 4000);
    }

    [Theory]
    [MemberData(nameof(ChromaFilters))]
    public void ChromaFilter_VectorMatchesScalar(string name)
    {
        (ChromaFilter scalar, ChromaFilter vector) = name switch
        {
            "VFilter8" => ((ChromaFilter)Vp8Dsp.VFilter8, (ChromaFilter)Vp8LoopFilterVector.VFilter8),
            "HFilter8" => (Vp8Dsp.HFilter8, Vp8LoopFilterVector.HFilter8),
            "VFilter8Inner" => (Vp8Dsp.VFilter8Inner, Vp8LoopFilterVector.VFilter8Inner),
            _ => (Vp8Dsp.HFilter8Inner, Vp8LoopFilterVector.HFilter8Inner)
        };

        var random = new Random(name.Length * 11 + name[0]);
        int changedRuns = 0;
        for (int round = 0; round < 4000; round++)
        {
            var u = Samples(random);
            var v = Samples(random);
            var (thresh, ithresh, hevThresh) = Thresholds(random);

            var expectedU = (byte[])u.Clone();
            var expectedV = (byte[])v.Clone();
            scalar(expectedU, expectedV, Origin, Stride, thresh, ithresh, hevThresh);
            var actualU = (byte[])u.Clone();
            var actualV = (byte[])v.Clone();
            vector(actualU, actualV, Origin, Stride, thresh, ithresh, hevThresh);

            Assert.True(expectedU.AsSpan().SequenceEqual(actualU), $"{name} U round {round}: thresh {thresh}, ithresh {ithresh}, hev {hevThresh}");
            Assert.True(expectedV.AsSpan().SequenceEqual(actualV), $"{name} V round {round}: thresh {thresh}, ithresh {ithresh}, hev {hevThresh}");
            if (!expectedU.AsSpan().SequenceEqual(u))
                changedRuns++;
        }

        Assert.InRange(changedRuns, 1000, 4000);
    }

    /// <summary>
    /// A block of samples like a decoded picture: a gradient with noise of a random strength, so
    /// some edges pass the filter's tests and some do not, with a few extreme values to reach the
    /// clamps.
    /// </summary>
    private static byte[] Samples(Random random)
    {
        var samples = new byte[Rows * Stride];
        int noise = random.Next(4) switch { 0 => 2, 1 => 6, 2 => 20, _ => 90 };
        int level = random.Next(256);
        int slopeX = random.Next(-3, 4), slopeY = random.Next(-3, 4);
        for (int y = 0; y < Rows; y++)
        {
            for (int x = 0; x < Stride; x++)
            {
                int value = level + slopeX * x + slopeY * y + random.Next(-noise, noise + 1);
                if (random.Next(40) == 0)
                    value = random.Next(2) * 255;
                samples[y * Stride + x] = (byte)Math.Clamp(value, 0, 255);
            }
        }

        return samples;
    }

    /// <summary>Thresholds over the whole range the frame header can produce.</summary>
    private static (int Thresh, int Ithresh, int HevThresh) Thresholds(Random random)
    {
        int level = 1 + random.Next(63);
        int inner = 1 + random.Next(level);
        int limit = 2 * level + inner;
        return (random.Next(2) == 0 ? limit : limit + 4, inner, random.Next(3));
    }
}
