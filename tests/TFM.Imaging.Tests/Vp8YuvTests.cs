using TFM.Imaging.WebP.Lossy;

namespace TFM.Imaging.Tests;

/// <summary>
/// The vector form of the fancy upsampler and YUV to RGB conversion must give the scalar form's
/// bytes (libwebp's) for every row length, since rows mix vector steps with a scalar tail.
/// </summary>
public class Vp8YuvTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpsampleLinePair_VectorMatchesScalar_AtEveryWidth(bool withBottomRow)
    {
        var random = new Random(withBottomRow ? 3 : 4);
        for (int round = 0; round < 6; round++)
        {
            for (int width = 1; width <= 90; width++)
            {
                int chromaWidth = (width + 1) >> 1;
                var topY = Samples(random, width, round);
                var bottomY = withBottomRow ? Samples(random, width, round) : [];
                var topU = Samples(random, chromaWidth, round);
                var topV = Samples(random, chromaWidth, round);
                var curU = Samples(random, chromaWidth, round);
                var curV = Samples(random, chromaWidth, round);

                // Guard bytes after each row show a store that runs past it.
                var expectedTop = Guarded(3 * width);
                var expectedBottom = Guarded(withBottomRow ? 3 * width : 0);
                Vp8Yuv.UpsampleLinePair(topY, bottomY, topU, topV, curU, curV,
                    expectedTop.AsSpan(0, 3 * width), withBottomRow ? expectedBottom.AsSpan(0, 3 * width) : default, width, vectorised: false);

                var actualTop = Guarded(3 * width);
                var actualBottom = Guarded(withBottomRow ? 3 * width : 0);
                Vp8Yuv.UpsampleLinePair(topY, bottomY, topU, topV, curU, curV,
                    actualTop.AsSpan(0, 3 * width), withBottomRow ? actualBottom.AsSpan(0, 3 * width) : default, width, vectorised: true);

                Assert.True(expectedTop.AsSpan().SequenceEqual(actualTop), $"top row, width {width}, round {round}");
                Assert.True(expectedBottom.AsSpan().SequenceEqual(actualBottom), $"bottom row, width {width}, round {round}");
            }
        }
    }

    /// <summary>
    /// Random samples; some rounds use only values near 0 and 255, the corners of the YUV cube,
    /// which lie outside RGB and so reach the conversion's floor at zero and cap at 255.
    /// </summary>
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
