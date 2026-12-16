using TFM.Imaging.Transform;

namespace TFM.Imaging.Tests;

/// <summary>
/// The vector forms of the resampler's two passes must give the scalar forms' bytes (Pillow's)
/// at every kernel length and row length, since both mix steps of eight and four with a scalar
/// tail, and the horizontal pass runs on into a kernel's trailing zeros where it can.
/// </summary>
public class ResamplerTests
{
    private const int One = 1 << 22;

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    public void Horizontal_VectorMatchesScalar_AtEveryKernelLength(int bpp)
    {
        var random = new Random(60 + bpp);
        const int sourceWidth = 61, rows = 3, firstRow = 1;
        for (int round = 0; round < 6; round++)
        {
            for (int kernelSize = 1; kernelSize <= 41; kernelSize++)
            {
                // Output samples with every count up to the kernel size, placed at the start, the
                // middle and hard against the end of the row, where a step may not run on.
                int width = 3 * kernelSize;
                var bounds = new int[2 * width];
                var kernel = new int[width * kernelSize];
                for (int xx = 0; xx < width; xx++)
                {
                    int count = xx / 3 + 1;
                    int xmin = (xx % 3) switch { 0 => 0, 1 => random.Next(sourceWidth - count + 1), _ => sourceWidth - count };
                    bounds[2 * xx] = xmin;
                    bounds[2 * xx + 1] = count;
                    Weights(random, kernel.AsSpan(xx * kernelSize, count), round);
                }

                int sourceStride = sourceWidth * bpp, targetStride = width * bpp;
                var source = new byte[(rows + firstRow) * sourceStride];
                Fill(random, source, round);

                byte[] expected = Guarded(rows * targetStride), actual = Guarded(rows * targetStride);
                Resampler.Horizontal(source, sourceStride, firstRow, expected.AsSpan(0, rows * targetStride), targetStride, rows, width, bpp, bounds, kernel, kernelSize, vectorised: false);
                Resampler.Horizontal(source, sourceStride, firstRow, actual.AsSpan(0, rows * targetStride), targetStride, rows, width, bpp, bounds, kernel, kernelSize, vectorised: true);
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"{bpp} bytes a pixel, kernel size {kernelSize}, round {round}");
            }
        }
    }

    [Fact]
    public void Vertical_VectorMatchesScalar_AtEveryRowLength()
    {
        var random = new Random(70);
        const int sourceRows = 23, height = 9;
        for (int round = 0; round < 6; round++)
        {
            for (int rowBytes = 1; rowBytes <= 70; rowBytes++)
            {
                int kernelSize = 1 + random.Next(12);
                var bounds = new int[2 * height];
                var kernel = new int[height * kernelSize];
                for (int yy = 0; yy < height; yy++)
                {
                    int count = 1 + random.Next(kernelSize);
                    bounds[2 * yy] = random.Next(sourceRows - count + 1);
                    bounds[2 * yy + 1] = count;
                    Weights(random, kernel.AsSpan(yy * kernelSize, count), round);
                }

                // Strides wider than the row, as a padded image has: the bytes between rows must stay.
                int sourceStride = rowBytes + round % 3, targetStride = rowBytes + 5;
                var source = new byte[sourceRows * sourceStride];
                Fill(random, source, round);

                byte[] expected = Guarded(height * targetStride), actual = Guarded(height * targetStride);
                Resampler.Vertical(source, sourceStride, expected.AsSpan(0, height * targetStride), targetStride, rowBytes, height, bounds, kernel, kernelSize, vectorised: false);
                Resampler.Vertical(source, sourceStride, actual.AsSpan(0, height * targetStride), targetStride, rowBytes, height, bounds, kernel, kernelSize, vectorised: true);
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"row of {rowBytes}, round {round}");
            }
        }
    }

    [Fact]
    public void Premultiply_VectorMatchesScalar_ForEverySampleAndAlpha()
    {
        // Every sample value against every alpha, the sample in each of the three colour places.
        var source = new byte[4 * 256 * 256];
        for (int alpha = 0; alpha < 256; alpha++)
        {
            for (int sample = 0; sample < 256; sample++)
            {
                int at = 4 * (alpha * 256 + sample);
                source[at] = (byte)sample;
                source[at + 1] = (byte)(255 - sample);
                source[at + 2] = (byte)(sample * 7);
                source[at + 3] = (byte)alpha;
            }
        }

        var expected = new byte[source.Length];
        var actual = new byte[source.Length];
        Resampler.Premultiply(source, expected, vectorised: false);
        Resampler.Premultiply(source, actual, vectorised: true);
        Assert.True(expected.AsSpan().SequenceEqual(actual));
    }

    [Fact]
    public void Premultiply_VectorMatchesScalar_AtEveryLength()
    {
        var random = new Random(80);
        for (int pixels = 1; pixels <= 40; pixels++)
        {
            var source = new byte[4 * pixels];
            random.NextBytes(source);
            byte[] expected = Guarded(4 * pixels), actual = Guarded(4 * pixels);
            Resampler.Premultiply(source, expected.AsSpan(0, 4 * pixels), vectorised: false);
            Resampler.Premultiply(source, actual.AsSpan(0, 4 * pixels), vectorised: true);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"{pixels} pixels");
        }
    }

    /// <summary>
    /// Weights in the resampler's fixed point. Most rounds sum to one with negative lobes, as a
    /// real kernel does; the last two are large and of either sign, so sums leave 0 to 255 and
    /// are clipped at both ends.
    /// </summary>
    private static void Weights(Random random, Span<int> weights, int round)
    {
        if (round >= 4)
        {
            for (int i = 0; i < weights.Length; i++)
                weights[i] = random.Next(-One / 4, One / 4);
            return;
        }

        int total = 0;
        for (int i = 0; i < weights.Length; i++)
        {
            weights[i] = random.Next(-One / 8, One / 2) / weights.Length;
            total += weights[i];
        }

        weights[weights.Length / 2] += One - total;
    }

    /// <summary>Random samples; odd rounds use only values near 0 and 255.</summary>
    private static void Fill(Random random, Span<byte> samples, int round)
    {
        random.NextBytes(samples);
        if (round % 2 == 1)
        {
            for (int i = 0; i < samples.Length; i++)
                samples[i] = (byte)(samples[i] < 128 ? samples[i] & 3 : 252 | samples[i]);
        }
    }

    /// <summary>A buffer with guard bytes after <paramref name="length"/>, to show a store that runs past it.</summary>
    private static byte[] Guarded(int length)
    {
        var buffer = new byte[length + 16];
        buffer.AsSpan().Fill(0xA5);
        return buffer;
    }
}
