using TFM.Imaging.Png;

namespace TFM.Imaging.Tests;

/// <summary>
/// The PNG unfilter has vector and scalar paths. Both must give what the PNG specification's
/// formulas give, for every filter, pixel size and row length, including rows too short for a
/// vector and the tails the vector steps leave to the scalar loops.
/// </summary>
public class PngFilterTests
{
    public static TheoryData<byte, int> FiltersAndPixelSizes()
    {
        var data = new TheoryData<byte, int>();
        for (byte filter = 0; filter <= 4; filter++)
            foreach (int bpp in (int[])[1, 2, 3, 4, 6, 8])
                data.Add(filter, bpp);
        return data;
    }

    [Theory]
    [MemberData(nameof(FiltersAndPixelSizes))]
    public void Unfilter_VectorAndScalarPaths_MatchTheSpecification(byte filter, int bpp)
    {
        var random = new Random(filter * 31 + bpp);
        for (int pixels = 1; pixels <= 70; pixels++)
        {
            int length = pixels * bpp;
            foreach (bool firstRow in (bool[])[false, true])
            {
                var filtered = new byte[length];
                var previous = firstRow ? [] : new byte[length];
                random.NextBytes(filtered);
                random.NextBytes(previous);

                // Photographs filter to small values around zero, which is where the Paeth
                // predictor's ties sit, so every other row is drawn from that range.
                if (pixels % 2 == 0)
                {
                    for (int i = 0; i < length; i++)
                    {
                        filtered[i] = (byte)(filtered[i] % 5 - 2);
                        if (!firstRow)
                            previous[i] = (byte)(100 + previous[i] % 4);
                    }
                }

                var expected = Reference(filter, filtered, previous, bpp);

                var scalar = new byte[length];
                PngFilter.Unfilter(filter, filtered, previous, scalar, bpp, vectorised: false);
                Assert.Equal(expected, scalar);

                var vector = new byte[length];
                PngFilter.Unfilter(filter, filtered, previous, vector, bpp, vectorised: true);
                Assert.Equal(expected, vector);

                var chosen = new byte[length];
                PngFilter.Unfilter(filter, filtered, previous, chosen, bpp);
                Assert.Equal(expected, chosen);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(8)]
    public void Unfilter_PaethOverFlatRuns_MatchesTheSpecification(int bpp)
    {
        // The vector path copies runs of flat colour at once. Rows here mix flat runs of every
        // length with noise, so runs start and end at every offset within a vector.
        var random = new Random(bpp);
        for (int round = 0; round < 300; round++)
        {
            int pixels = 1 + random.Next(120);
            int length = pixels * bpp;
            var filtered = new byte[length];
            var previous = new byte[length];
            int p = 0;
            while (p < pixels)
            {
                int run = Math.Min(pixels - p, 1 + random.Next(40));
                bool flatAbove = random.Next(4) != 0;
                bool zeroResidual = random.Next(4) != 0;
                var colour = new byte[bpp];
                random.NextBytes(colour);
                for (int k = p; k < p + run; k++)
                {
                    for (int j = 0; j < bpp; j++)
                    {
                        previous[k * bpp + j] = flatAbove ? colour[j] : (byte)random.Next(256);
                        filtered[k * bpp + j] = zeroResidual ? (byte)0 : (byte)random.Next(256);
                    }
                }

                p += run;
            }

            var expected = Reference(PngFilter.Paeth, filtered, previous, bpp);

            var vector = new byte[length + 16];
            vector.AsSpan().Fill(0xA5);
            PngFilter.Unfilter(PngFilter.Paeth, filtered, previous, vector.AsSpan(0, length), bpp, vectorised: true);
            Assert.Equal(expected, vector[..length]);
            Assert.All(vector[length..], b => Assert.Equal(0xA5, b));

            var scalar = new byte[length];
            PngFilter.Unfilter(PngFilter.Paeth, filtered, previous, scalar, bpp, vectorised: false);
            Assert.Equal(expected, scalar);
        }
    }

    [Fact]
    public void Unfilter_DoesNotWritePastTheRow()
    {
        var random = new Random(11);
        for (byte filter = 0; filter <= 4; filter++)
        {
            foreach (int bpp in (int[])[1, 2, 3, 4, 6, 8])
            {
                for (int pixels = 1; pixels <= 40; pixels++)
                {
                    int length = pixels * bpp;
                    var filtered = new byte[length];
                    var previous = new byte[length];
                    random.NextBytes(filtered);
                    random.NextBytes(previous);

                    var output = new byte[length + 32];
                    output.AsSpan().Fill(0xA5);
                    PngFilter.Unfilter(filter, filtered, previous, output.AsSpan(0, length), bpp, vectorised: true);

                    Assert.Equal(Reference(filter, filtered, previous, bpp), output[..length]);
                    Assert.All(output[length..], b => Assert.Equal(0xA5, b));
                }
            }
        }
    }

    [Fact]
    public void Unfilter_UnknownFilterType_IsCorrupt()
    {
        var error = Assert.Throws<ImagingException>(() => PngFilter.Unfilter(5, new byte[4], new byte[4], new byte[4], 1));
        Assert.Equal(ImagingErrorKind.Corrupt, error.Kind);
    }

    /// <summary>The PNG specification's reconstruction functions, byte by byte.</summary>
    private static byte[] Reference(byte filter, byte[] filtered, byte[] previous, int bpp)
    {
        var output = new byte[filtered.Length];
        for (int i = 0; i < filtered.Length; i++)
        {
            int a = i >= bpp ? output[i - bpp] : 0;
            int b = previous.Length > 0 ? previous[i] : 0;
            int c = previous.Length > 0 && i >= bpp ? previous[i - bpp] : 0;
            int predicted = filter switch
            {
                PngFilter.None => 0,
                PngFilter.Sub => a,
                PngFilter.Up => b,
                PngFilter.Average => (a + b) >> 1,
                _ => Paeth(a, b, c)
            };
            output[i] = (byte)(filtered[i] + predicted);
        }
        return output;
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
