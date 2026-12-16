using TFM.Imaging.Jpeg;

namespace TFM.Imaging.Tests;

/// <summary>
/// The vector forms of the JPEG decoder's colour conversion and upsampling must give the scalar
/// forms' bytes (libjpeg-turbo's) at every row length, since rows mix vector steps with a scalar tail.
/// </summary>
public class JpegOutputTests
{
    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void YccToRgb_VectorMatchesScalar_AtEveryWidth(int step)
    {
        var random = new Random(40 + step);
        for (int round = 0; round < 12; round++)
        {
            for (int width = 1; width <= 70; width++)
            {
                byte[] y = Samples(random, width, round), cb = Samples(random, width, round), cr = Samples(random, width, round);

                // Guard bytes after the row show a store that runs past it. With a step of 4 the
                // fourth byte is the caller's: both forms start from the same bytes there.
                var expected = new byte[width * step + 16];
                var actual = new byte[width * step + 16];
                expected.AsSpan().Fill(0xA5);
                actual.AsSpan().Fill(0xA5);
                JpegOutput.YccToRgb(y, cb, cr, expected.AsSpan(0, width * step), width, step, vectorised: false);
                JpegOutput.YccToRgb(y, cb, cr, actual.AsSpan(0, width * step), width, step, vectorised: true);
                if (step == 4)
                {
                    for (int x = 0; x < width; x++)
                        expected[4 * x + 3] = actual[4 * x + 3] = 0;
                }

                Assert.True(expected.AsSpan().SequenceEqual(actual), $"width {width}, round {round}");
            }
        }
    }

    /// <summary>Neutral chroma leaves grey as it is, and full chroma reaches the ends of each channel.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void YccToRgb_GivesTheJfifValues(bool vectorised)
    {
        var y = new byte[259];
        var cb = new byte[259];
        var cr = new byte[259];
        for (int level = 0; level < 256; level++)
        {
            y[level] = (byte)level;
            cb[level] = cr[level] = 128;
        }

        // The JFIF red, green and blue primaries.
        (y[256], cb[256], cr[256]) = (76, 85, 255);
        (y[257], cb[257], cr[257]) = (150, 44, 21);
        (y[258], cb[258], cr[258]) = (29, 255, 107);

        var rgb = new byte[3 * 259];
        JpegOutput.YccToRgb(y, cb, cr, rgb, 259, 3, vectorised);
        for (int level = 0; level < 256; level++)
            Assert.Equal((level, level, level), (rgb[3 * level], rgb[3 * level + 1], rgb[3 * level + 2]));
        Assert.Equal((254, 0, 0), (rgb[3 * 256], rgb[3 * 256 + 1], rgb[3 * 256 + 2]));
        Assert.Equal((0, 255, 1), (rgb[3 * 257], rgb[3 * 257 + 1], rgb[3 * 257 + 2]));
        Assert.Equal((0, 0, 254), (rgb[3 * 258], rgb[3 * 258 + 1], rgb[3 * 258 + 2]));
    }

    [Fact]
    public void FancyUpsampling_VectorMatchesScalar_AtEveryWidth()
    {
        var random = new Random(50);
        for (int round = 0; round < 12; round++)
        {
            for (int width = 1; width <= 70; width++)
            {
                byte[] input = Samples(random, width, round), near = Samples(random, width, round);

                // Guard bytes after each row show a store that runs past it.
                byte[] expected = Guarded(2 * width), actual = Guarded(2 * width);
                JpegOutput.UpsampleH2V1(input, expected.AsSpan(0, 2 * width), vectorised: false);
                JpegOutput.UpsampleH2V1(input, actual.AsSpan(0, 2 * width), vectorised: true);
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"2:1 across, width {width}, round {round}");

                expected = Guarded(2 * width);
                actual = Guarded(2 * width);
                JpegOutput.UpsampleH2V2(input, near, expected.AsSpan(0, 2 * width), vectorised: false);
                JpegOutput.UpsampleH2V2(input, near, actual.AsSpan(0, 2 * width), vectorised: true);
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"2:1 both ways, width {width}, round {round}");

                foreach (int bias in (int[])[1, 2])
                {
                    expected = Guarded(width);
                    actual = Guarded(width);
                    JpegOutput.UpsampleH1V2(input, near, bias, expected.AsSpan(0, width), vectorised: false);
                    JpegOutput.UpsampleH1V2(input, near, bias, actual.AsSpan(0, width), vectorised: true);
                    Assert.True(expected.AsSpan().SequenceEqual(actual), $"2:1 down, width {width}, bias {bias}, round {round}");
                }
            }
        }
    }

    /// <summary>A flat row stays flat, and the ends repeat themselves: no value outside the input's range appears.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FancyUpsampling_OfAFlatRow_IsFlat(bool vectorised)
    {
        foreach (int level in (int[])[0, 1, 127, 254, 255])
        {
            var input = new byte[40];
            input.AsSpan().Fill((byte)level);
            var output = new byte[80];
            JpegOutput.UpsampleH2V1(input, output, vectorised);
            Assert.True(output.AsSpan().IndexOfAnyExcept((byte)level) < 0);
            JpegOutput.UpsampleH2V2(input, input, output, vectorised);
            Assert.True(output.AsSpan().IndexOfAnyExcept((byte)level) < 0);
            JpegOutput.UpsampleH1V2(input, input, 1, output.AsSpan(0, 40), vectorised);
            Assert.True(output.AsSpan(0, 40).IndexOfAnyExcept((byte)level) < 0);
        }
    }

    private static byte[] Guarded(int length)
    {
        var buffer = new byte[length + 16];
        buffer.AsSpan(length).Fill(0xA5);
        return buffer;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Interleave_VectorMatchesScalar_AtEveryWidth(bool invert)
    {
        var random = new Random(90);
        for (int width = 1; width <= 70; width++)
        {
            byte[] c0 = Samples(random, width, width), c1 = Samples(random, width, 0), c2 = Samples(random, width, 0), c3 = Samples(random, width, width);
            byte[] expected = Guarded(4 * width), actual = Guarded(4 * width);
            JpegOutput.Interleave(c0, c1, c2, c3, expected.AsSpan(0, 4 * width), width, invert, vectorised: false);
            JpegOutput.Interleave(c0, c1, c2, c3, actual.AsSpan(0, 4 * width), width, invert, vectorised: true);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"width {width}");

            // The scalar form is the plain definition.
            for (int x = 0; x < width; x++)
            {
                Assert.Equal(invert ? 255 - c0[x] : c0[x], expected[4 * x]);
                Assert.Equal(invert ? 255 - c3[x] : c3[x], expected[4 * x + 3]);
            }
        }
    }

    /// <summary>Random samples; some rounds use only values near 0 and 255, where the conversion clips.</summary>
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
}
