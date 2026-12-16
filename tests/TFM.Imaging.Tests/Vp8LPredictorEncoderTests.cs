using TFM.Imaging.WebP.Lossless;

namespace TFM.Imaging.Tests;

/// <summary>
/// The vector forms of the lossless encoder's per-row helpers must count and compute what the
/// scalar forms (libwebp's) do, for every row length, since rows mix vector steps with a scalar tail.
/// </summary>
public class Vp8LPredictorEncoderTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void BlueSearch_ThatWalksFarFromZero_StillEncodes(int seed)
    {
        // The blue cross-colour search remembers the pairs it has costed in a map 64 either side
        // of zero. On tiles like these (noise under an alpha ramp, at method 4) the best
        // multiplier moves further out than that within a round, which used to index past the map.
        using var image = new PixelImage(48, 40, PixelLayout.Rgba8);
        new Random(seed).NextBytes(image.Pixels.Span);
        for (int y = 0; y < 40; y++)
        {
            for (int x = 0; x < 48; x++)
                image.Pixels.Span[4 * (y * 48 + x) + 3] = (byte)(y * 255 / 39);
        }

        foreach (int quality in new[] { 75, 100 })
        {
            var encoded = ImageEncoder.EncodeWebP(image, new WebPEncodeOptions { Lossless = true, Quality = quality, HigherEffort = true });
            using var decoded = ImageDecoder.DecodePixels(encoded);
            Assert.Equal(image.Pixels.ToArray(), decoded.Pixels.ToArray());
        }
    }

    [Fact]
    public void CollectRed_VectorMatchesScalar_AtEveryWidth()
    {
        var random = new Random(21);
        for (int round = 0; round < 40; round++)
        {
            sbyte greenToRed = Multiplier(random, round);
            for (int width = 1; width <= 40; width++)
            {
                var row = Pixels(random, width, round);
                var expected = new uint[256];
                Vp8LPredictorEncoder.CollectRed(row, greenToRed, expected, vectorised: false);
                var actual = new uint[256];
                Vp8LPredictorEncoder.CollectRed(row, greenToRed, actual, vectorised: true);

                Assert.True(expected.AsSpan().SequenceEqual(actual), $"width {width}, multiplier {greenToRed}, round {round}");
                Assert.Equal(width, expected.Sum(c => c));
            }
        }
    }

    [Fact]
    public void CollectBlue_VectorMatchesScalar_AtEveryWidth()
    {
        var random = new Random(22);
        for (int round = 0; round < 40; round++)
        {
            sbyte greenToBlue = Multiplier(random, round);
            sbyte redToBlue = Multiplier(random, round + 1);
            for (int width = 1; width <= 40; width++)
            {
                var row = Pixels(random, width, round);
                var expected = new uint[256];
                Vp8LPredictorEncoder.CollectBlue(row, greenToBlue, redToBlue, expected, vectorised: false);
                var actual = new uint[256];
                Vp8LPredictorEncoder.CollectBlue(row, greenToBlue, redToBlue, actual, vectorised: true);

                Assert.True(expected.AsSpan().SequenceEqual(actual), $"width {width}, multipliers {greenToBlue} and {redToBlue}, round {round}");
                Assert.Equal(width, expected.Sum(c => c));
            }
        }
    }

    /// <summary>With no multiplier the channel is counted as it is; with one of 32 (1.0) green comes off it whole.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Collect_AppliesTheMultiplierAsThreePointFiveFixedPoint(bool vectorised)
    {
        // Red 200, green 16, blue 7 with alpha 255; then green -16 (240) for the sign.
        uint[] row = [0xFFC81007, 0xFFC81007, 0xFFC8F007, 0xFFC81007, 0xFFC81007];

        var red = new uint[256];
        Vp8LPredictorEncoder.CollectRed(row, 0, red, vectorised);
        Assert.Equal(5u, red[200]);

        red = new uint[256];
        Vp8LPredictorEncoder.CollectRed(row, 32, red, vectorised);
        Assert.Equal(4u, red[200 - 16]);
        Assert.Equal(1u, red[200 + 16]);

        var blue = new uint[256];
        Vp8LPredictorEncoder.CollectBlue(row, 32, 0, blue, vectorised);
        Assert.Equal(4u, blue[(7 - 16) & 0xFF]);
        Assert.Equal(1u, blue[7 + 16]);

        // Red 200 is -56 as a signed byte: -56 * 16 >> 5 is -28.
        blue = new uint[256];
        Vp8LPredictorEncoder.CollectBlue(row, 0, 16, blue, vectorised);
        Assert.Equal(5u, blue[7 + 28]);
    }

    /// <summary>All fourteen predictors, on the first row, the first column and inside the image, from every start.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    public void Residuals_VectorMatchesScalar_AtEveryWidth(int mode)
    {
        var random = new Random(30 + mode);
        for (int round = 0; round < 12; round++)
        {
            for (int width = 1; width <= 40; width++)
            {
                // The row above reaches one pixel past the row, as the encoder's rows do.
                var current = Pixels(random, width, round);
                var upper = Pixels(random, width + 1, round);

                // Smooth rows put Select and the clamps on their ties and edges.
                if (round % 4 == 1)
                {
                    for (int i = 0; i < width; i++)
                    {
                        current[i] = 0xFF000000u | (uint)(100 + i % 3) * 0x010101u;
                        upper[i] = 0xFF000000u | (uint)(100 + (i + round) % 3) * 0x010101u;
                    }
                }

                foreach (int y in (int[])[0, 1])
                {
                    foreach (int start in (int[])[0, 1, 2, 5])
                    {
                        if (start >= width)
                            continue;
                        int count = width - start;

                        // Guard values after the run show a store that runs past it.
                        var expected = new uint[count + 4];
                        expected.AsSpan(count).Fill(0xA5A5A5A5);
                        Vp8LPredictorEncoder.Residuals(mode, current, upper, y, start, expected.AsSpan(0, count), vectorised: false);
                        var actual = new uint[count + 4];
                        actual.AsSpan(count).Fill(0xA5A5A5A5);
                        Vp8LPredictorEncoder.Residuals(mode, current, upper, y, start, actual.AsSpan(0, count), vectorised: true);

                        Assert.True(expected.AsSpan().SequenceEqual(actual), $"mode {mode}, width {width}, start {start}, row {y}, round {round}");
                    }
                }
            }
        }
    }

    /// <summary>
    /// Low effort (libwebp's method 0) searches no modes: every tile takes the select predictor
    /// at the tile size given, and the image becomes its residuals under it.
    /// </summary>
    [Theory]
    [InlineData(1, 1, 2)]
    [InlineData(5, 3, 2)]
    [InlineData(33, 9, 3)]
    [InlineData(70, 41, 5)]
    public void ResidualImage_LowEffort_UsesTheSelectPredictorEverywhere(int width, int height, int bits)
    {
        const int select = 11;
        var source = Pixels(new Random(width * 31 + height), width * height, round: 0);
        var argb = (uint[])source.Clone();
        var modes = new uint[width * height];
        int tiles = Vp8LEntropy.SubSampleSize(width, bits) * Vp8LEntropy.SubSampleSize(height, bits);

        int best = Vp8LPredictorEncoder.ResidualImage(width, height, bits, lowEffort: true, argb, modes);

        Assert.Equal(bits, best);
        Assert.All(modes[..tiles], m => Assert.Equal(0xFF000000u | ((uint)select << 8), m));
        var expected = new uint[width];
        var upper = new uint[width + 1];
        for (int y = 0; y < height; y++)
        {
            // The row above, and past its end the first pixel of this row: the top-right of its last pixel.
            if (y > 0)
                source.AsSpan((y - 1) * width, width + 1).CopyTo(upper);
            Vp8LPredictorEncoder.Residuals(select, source.AsSpan(y * width, width), upper, y, 0, expected, vectorised: false);
            Assert.True(expected.AsSpan().SequenceEqual(argb.AsSpan(y * width, width)), $"row {y}");
        }
    }

    private static sbyte Multiplier(Random random, int round) => (round % 4) switch
    {
        0 => sbyte.MinValue,
        1 => sbyte.MaxValue,
        _ => (sbyte)random.Next(-128, 128)
    };

    /// <summary>Random pixels; some rounds use only the ends of each channel, where the products are largest.</summary>
    private static uint[] Pixels(Random random, int count, int round)
    {
        var pixels = new uint[count];
        for (int i = 0; i < count; i++)
        {
            uint p = (uint)random.NextInt64(0, 1L << 32);
            if (round % 3 == 2)
            {
                // Each channel 0, 1, 254 or 255.
                uint ends = 0;
                for (int shift = 0; shift < 32; shift += 8)
                    ends |= ((p >> shift & 0x80) != 0 ? 0xFEu : 0u | (p >> shift & 1)) << shift | (p >> shift & 1) << shift;
                p = ends;
            }
            pixels[i] = p;
        }

        return pixels;
    }
}
