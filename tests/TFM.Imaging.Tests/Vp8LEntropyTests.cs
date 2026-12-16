using TFM.Imaging.WebP.Lossless;

namespace TFM.Imaging.Tests;

public class Vp8LEntropyTests
{
    /// <summary>
    /// The combined entropy takes the second population's terms ready made and visits only the
    /// symbols the first holds. It must give the number libwebp's plain sum over all 256 gives:
    /// the encoder's choices of predictor and colour multipliers hang on it.
    /// </summary>
    [Fact]
    public void CombinedShannonEntropy_IsLibwebpsSumOverEverySymbol()
    {
        var random = new Random(41);
        var x = new uint[256];
        var y = new uint[256];
        var slog = new ulong[256];
        for (int round = 0; round < 400; round++)
        {
            // Sparse and full populations, small counts and counts past every range of the logarithm.
            int xLimit = (round % 4) switch { 0 => 3, 1 => 300, 2 => 5000, _ => 70_000 };
            int yLimit = (round % 5) switch { 0 => 1, 1 => 200, 2 => 5000, 3 => 70_000, _ => 3_000_000 };
            for (int i = 0; i < 256; i++)
            {
                x[i] = random.Next(round % 3 + 1) == 0 ? (uint)random.Next(xLimit) : 0;
                y[i] = random.Next(round % 2 + 1) == 0 ? (uint)random.Next(yLimit) : 0;
            }

            Vp8LEntropy.PrepareCombined(y, slog, out ulong total, out uint sum);
            Assert.Equal(Plain(x, y), Vp8LEntropy.CombinedShannonEntropy(x, y, slog, total, sum));
        }
    }

    /// <summary>libwebp's CombinedShannonEntropy_C.</summary>
    private static ulong Plain(uint[] x, uint[] y)
    {
        ulong result = 0;
        uint sumX = 0, sumXY = 0;
        for (int i = 0; i < 256; i++)
        {
            uint xi = x[i];
            if (xi != 0)
            {
                uint xy = xi + y[i];
                sumX += xi;
                result += Vp8LEntropy.FastSLog2(xi);
                sumXY += xy;
                result += Vp8LEntropy.FastSLog2(xy);
            }
            else if (y[i] != 0)
            {
                sumXY += y[i];
                result += Vp8LEntropy.FastSLog2(y[i]);
            }
        }

        return Vp8LEntropy.FastSLog2(sumX) + Vp8LEntropy.FastSLog2(sumXY) - result;
    }
}
