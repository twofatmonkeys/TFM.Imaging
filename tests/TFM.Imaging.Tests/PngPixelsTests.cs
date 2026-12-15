using TFM.Imaging.Png;

namespace TFM.Imaging.Tests;

/// <summary>The vector and scalar forms of PNG row conversion must agree for every row width.</summary>
public class PngPixelsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SplitRgba8_SeparatesColourAndAlpha_AtEveryWidth(bool vectorised)
    {
        var random = new Random(5);
        for (int width = 1; width <= 67; width++)
        {
            var raw = new byte[4 * width];
            random.NextBytes(raw);

            // Guard bytes after each plane show a store that runs past the row.
            var colour = new byte[3 * width + 16];
            var alpha = new byte[width + 16];
            colour.AsSpan().Fill(0xA5);
            alpha.AsSpan().Fill(0xA5);

            PngPixels.SplitRgba8(raw, colour.AsSpan(0, 3 * width), alpha.AsSpan(0, width), vectorised);

            for (int p = 0; p < width; p++)
            {
                Assert.Equal(raw[4 * p], colour[3 * p]);
                Assert.Equal(raw[4 * p + 1], colour[3 * p + 1]);
                Assert.Equal(raw[4 * p + 2], colour[3 * p + 2]);
                Assert.Equal(raw[4 * p + 3], alpha[p]);
            }

            Assert.All(colour[(3 * width)..], b => Assert.Equal(0xA5, b));
            Assert.All(alpha[width..], b => Assert.Equal(0xA5, b));
        }
    }
}
