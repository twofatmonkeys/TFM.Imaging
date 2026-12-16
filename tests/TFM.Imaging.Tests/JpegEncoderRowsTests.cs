using TFM.Imaging.Jpeg;

namespace TFM.Imaging.Tests;

/// <summary>
/// The vector forms of the JPEG encoder's colour conversion and chroma downsampling must give the
/// scalar forms' bytes (libjpeg's) for every row length, since rows mix vector steps with a
/// scalar tail.
/// </summary>
public class JpegEncoderRowsTests
{
    [Fact]
    public void RgbToYcc_VectorMatchesScalar_AtEveryWidth()
    {
        var random = new Random(11);
        for (int round = 0; round < 6; round++)
        {
            for (int width = 1; width <= 70; width++)
            {
                var rgb = Samples(random, 3 * width, round);

                // Guard bytes after each row show a store that runs past it.
                byte[] expectedY = Guarded(width), expectedCb = Guarded(width), expectedCr = Guarded(width);
                JpegEncoder.RgbToYcc(rgb, expectedY.AsSpan(0, width), expectedCb.AsSpan(0, width), expectedCr.AsSpan(0, width), vectorised: false);
                byte[] actualY = Guarded(width), actualCb = Guarded(width), actualCr = Guarded(width);
                JpegEncoder.RgbToYcc(rgb, actualY.AsSpan(0, width), actualCb.AsSpan(0, width), actualCr.AsSpan(0, width), vectorised: true);

                Assert.True(expectedY.AsSpan().SequenceEqual(actualY), $"Y, width {width}, round {round}");
                Assert.True(expectedCb.AsSpan().SequenceEqual(actualCb), $"Cb, width {width}, round {round}");
                Assert.True(expectedCr.AsSpan().SequenceEqual(actualCr), $"Cr, width {width}, round {round}");
            }
        }
    }

    /// <summary>Grey maps to itself with neutral chroma, and the primaries to the values the JFIF matrix gives.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RgbToYcc_GivesTheJfifValues(bool vectorised)
    {
        var rgb = new byte[3 * 259];
        for (int level = 0; level < 256; level++)
            rgb.AsSpan(3 * level, 3).Fill((byte)level);
        rgb[3 * 256] = 255;
        rgb[3 * 257 + 1] = 255;
        rgb[3 * 258 + 2] = 255;

        byte[] y = new byte[259], cb = new byte[259], cr = new byte[259];
        JpegEncoder.RgbToYcc(rgb, y, cb, cr, vectorised);

        for (int level = 0; level < 256; level++)
        {
            Assert.Equal(level, y[level]);
            Assert.Equal(128, cb[level]);
            Assert.Equal(128, cr[level]);
        }

        Assert.Equal((76, 85, 255), (y[256], cb[256], cr[256]));
        Assert.Equal((150, 44, 21), (y[257], cb[257], cr[257]));
        Assert.Equal((29, 255, 107), (y[258], cb[258], cr[258]));
    }

    [Fact]
    public void Downsample_VectorMatchesScalar_AtEveryWidth()
    {
        var random = new Random(12);
        for (int round = 0; round < 6; round++)
        {
            for (int halfWidth = 1; halfWidth <= 40; halfWidth++)
            {
                int width = 2 * halfWidth, rows = 2 * (1 + round % 3);
                var full = Samples(random, width * rows, round);

                var expected = Guarded(halfWidth * rows / 2);
                JpegEncoder.Downsample(full, width, expected.AsSpan(0, halfWidth * rows / 2), vectorised: false);
                var actual = Guarded(halfWidth * rows / 2);
                JpegEncoder.Downsample(full, width, actual.AsSpan(0, halfWidth * rows / 2), vectorised: true);

                Assert.True(expected.AsSpan().SequenceEqual(actual), $"width {width}, round {round}");
            }
        }
    }

    /// <summary>Each 2x2 group is its sum plus 1 or 2 in turn along the row, over 4.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Downsample_AlternatesItsRoundingBias(bool vectorised)
    {
        // Groups that sum to 4n + 2 show the bias: 1 rounds them down, 2 rounds them up.
        var full = new byte[2 * 36];
        for (int x = 0; x < 18; x++)
        {
            full[2 * x] = (byte)(10 * x + 1);
            full[2 * x + 1] = (byte)(10 * x + 1);
            full[36 + 2 * x] = (byte)(10 * x);
            full[36 + 2 * x + 1] = (byte)(10 * x);
        }

        var halved = new byte[18];
        JpegEncoder.Downsample(full, 36, halved, vectorised);

        for (int x = 0; x < 18; x++)
            Assert.Equal(10 * x + (x & 1), halved[x]);
    }

    /// <summary>Random samples; some rounds use only values near 0 and 255.</summary>
    private static byte[] Samples(Random random, int count, int round)
    {
        var samples = new byte[count];
        random.NextBytes(samples);
        if (round % 3 == 2)
        {
            for (int i = 0; i < count; i++)
                samples[i] = (byte)(samples[i] < 128 ? samples[i] & 3 : 252 | samples[i]);
        }

        return samples;
    }

    private static byte[] Guarded(int length)
    {
        var buffer = new byte[length + 16];
        buffer.AsSpan(length).Fill(0xA5);
        return buffer;
    }
}
