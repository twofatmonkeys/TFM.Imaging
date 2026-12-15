using TFM.Imaging.WebP.Lossless;

namespace TFM.Imaging.Tests;

/// <summary>
/// The vector forms of the lossless WebP pixel loops against their scalar forms, at every length
/// around a vector's width, since each mixes vector steps with a scalar tail.
/// </summary>
public class Vp8LVectorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SplitArgb_SeparatesColourAndAlpha_AtEveryLength(bool vectorised)
    {
        // The vector form reads each pixel as bytes in memory, which only means the same thing
        // on little endian hardware, the only kind the decoder uses it on.
        if (vectorised && !BitConverter.IsLittleEndian)
            return;

        var random = new Random(9);
        for (int count = 0; count <= 70; count++)
        {
            foreach (bool opaque in (bool[])[false, true])
            {
                var argb = new uint[count];
                for (int i = 0; i < count; i++)
                    argb[i] = (uint)random.Next() << 1 | (opaque ? 0xFF000000 : 0);

                // One pixel that is not opaque, at each end in turn, must be noticed.
                if (!opaque && count > 0)
                    argb[count % 2 == 0 ? 0 : count - 1] &= 0x7FFFFFFF;

                var rgb = new byte[3 * count + 16];
                var alpha = new byte[count + 16];
                rgb.AsSpan().Fill(0xA5);
                alpha.AsSpan().Fill(0xA5);

                bool allOpaque = Vp8LDecoder.SplitArgb(argb, rgb.AsSpan(0, 3 * count), alpha.AsSpan(0, count), vectorised);

                Assert.Equal(opaque || count == 0, allOpaque);
                for (int i = 0; i < count; i++)
                {
                    Assert.Equal((byte)(argb[i] >> 16), rgb[3 * i]);
                    Assert.Equal((byte)(argb[i] >> 8), rgb[3 * i + 1]);
                    Assert.Equal((byte)argb[i], rgb[3 * i + 2]);
                    Assert.Equal((byte)(argb[i] >> 24), alpha[i]);
                }

                Assert.All(rgb[(3 * count)..], b => Assert.Equal(0xA5, b));
                Assert.All(alpha[count..], b => Assert.Equal(0xA5, b));
            }
        }
    }

    [Fact]
    public void AddGreen_VectorMatchesScalar_AtEveryLength()
    {
        var random = new Random(21);
        for (int count = 0; count <= 70; count++)
        {
            var pixels = RandomPixels(random, count);
            var expected = (uint[])pixels.Clone();
            Vp8LTransforms.AddGreen(expected, vectorised: false);

            // The scalar form itself: green added to red and to blue, each modulo 256.
            for (int i = 0; i < count; i++)
            {
                uint p = pixels[i], green = (p >> 8) & 0xFF;
                Assert.Equal((p & 0xFF00FF00) | ((((p >> 16) + green) & 0xFF) << 16) | ((p + green) & 0xFF), expected[i]);
            }

            var actual = (uint[])pixels.Clone();
            Vp8LTransforms.AddGreen(actual, vectorised: true);
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void CrossColour_VectorMatchesScalar_ForEveryTileAndRowWidth()
    {
        var random = new Random(33);
        for (int bits = 2; bits <= 5; bits++)
        {
            for (int width = 1; width <= 70; width++)
            {
                const int Height = 5;
                var pixels = RandomPixels(random, width * Height);
                int tilesPerRow = Vp8LTransforms.SubSampleSize(width, bits);
                var multipliers = RandomPixels(random, tilesPerRow * Vp8LTransforms.SubSampleSize(Height, bits));

                var expected = (uint[])pixels.Clone();
                Vp8LTransforms.CrossColour(expected, width, Height, bits, multipliers, vectorised: false);
                var actual = (uint[])pixels.Clone();
                Vp8LTransforms.CrossColour(actual, width, Height, bits, multipliers, vectorised: true);

                Assert.True(expected.AsSpan().SequenceEqual(actual), $"tile bits {bits}, width {width}");
                Assert.False(expected.AsSpan().SequenceEqual(pixels));
            }
        }
    }

    private static uint[] RandomPixels(Random random, int count)
    {
        var pixels = new uint[count];
        for (int i = 0; i < count; i++)
            pixels[i] = (uint)random.NextInt64(1L << 32);
        return pixels;
    }
}
