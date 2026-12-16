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

    /// <summary>
    /// The encoder's filters: the vector and scalar paths must give the same bytes, and the bytes
    /// must be the ones the specification's unfilter turns back into the row.
    /// </summary>
    [Theory]
    [MemberData(nameof(FiltersAndPixelSizes))]
    public void Filter_VectorAndScalarPaths_MatchAndUnfilterToTheRow(byte filter, int bpp)
    {
        var random = new Random(filter * 37 + bpp);
        for (int pixels = 1; pixels <= 70; pixels++)
        {
            int length = pixels * bpp;
            foreach (bool firstRow in (bool[])[false, true])
            {
                var row = new byte[length];
                var previous = firstRow ? [] : new byte[length];
                random.NextBytes(row);
                random.NextBytes(previous);

                // Smooth rows put the Paeth predictor on its ties; extremes reach both ends of a byte.
                if (pixels % 3 == 1)
                {
                    for (int i = 0; i < length; i++)
                    {
                        row[i] = (byte)(100 + row[i] % 4);
                        if (!firstRow)
                            previous[i] = (byte)(100 + previous[i] % 4);
                    }
                }
                else if (pixels % 3 == 2)
                {
                    for (int i = 0; i < length; i++)
                    {
                        row[i] = (byte)(row[i] < 128 ? 0 : 255);
                        if (!firstRow)
                            previous[i] = (byte)(previous[i] < 128 ? 0 : 255);
                    }
                }

                // Guard bytes after the row show a store that runs past it.
                var scalar = new byte[length + 16];
                scalar.AsSpan(length).Fill(0xA5);
                PngFilter.Filter(filter, row, previous, scalar.AsSpan(0, length), bpp, vectorised: false);

                var vector = new byte[length + 16];
                vector.AsSpan(length).Fill(0xA5);
                PngFilter.Filter(filter, row, previous, vector.AsSpan(0, length), bpp, vectorised: true);
                Assert.Equal(scalar, vector);

                Assert.Equal(row, Reference(filter, scalar[..length], previous, bpp));
                Assert.Equal(PngFilter.SumOfMagnitudes(scalar.AsSpan(0, length), vectorised: false), PngFilter.SumOfMagnitudes(vector.AsSpan(0, length), vectorised: true));
            }
        }
    }

    [Fact]
    public void SumOfMagnitudes_VectorMatchesScalar_AndCountsBytesAsSigned()
    {
        var random = new Random(5);
        for (int length = 0; length <= 100; length++)
        {
            var bytes = new byte[length];
            random.NextBytes(bytes);
            long expected = 0;
            foreach (byte b in bytes)
                expected += Math.Abs((int)(sbyte)b);
            Assert.Equal(expected, PngFilter.SumOfMagnitudes(bytes, vectorised: false));
            Assert.Equal(expected, PngFilter.SumOfMagnitudes(bytes, vectorised: true));
        }

        // Long enough for the vector path to empty its 16-bit lanes several times, at the largest magnitude.
        foreach (int length in (int[])[4079, 4080, 4081, 4096, 20_000, 70_003])
        {
            var bytes = new byte[length];
            bytes.AsSpan().Fill(0x80);
            Assert.Equal(128L * length, PngFilter.SumOfMagnitudes(bytes, vectorised: false));
            Assert.Equal(128L * length, PngFilter.SumOfMagnitudes(bytes, vectorised: true));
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

    [Fact]
    public void BestFilter_TriesSubUpAndPaethOnly_AndKeepsTheSmallestSum()
    {
        var random = new Random(17);
        const int bpp = 3, length = 48;
        var candidates = new byte[3 * (length + 1)];
        for (int round = 0; round < 200; round++)
        {
            var row = new byte[length];
            var previous = round % 5 == 0 ? [] : new byte[length];
            random.NextBytes(row);
            random.NextBytes(previous);
            // Constant rows make None and Average competitive; they must still not be chosen.
            if (round % 3 == 0)
                Array.Fill(row, (byte)random.Next(256));

            var chosen = PngEncoder.BestFilter(row, previous, bpp, candidates);

            byte filter = chosen[0];
            Assert.Contains(filter, (byte[])[1, 2, 4]);
            long Sum(byte f)
            {
                var filtered = new byte[length];
                PngFilter.Filter(f, row, previous, filtered, bpp);
                return PngFilter.SumOfMagnitudes(filtered);
            }

            Assert.Equal(Math.Min(Sum(1), Math.Min(Sum(2), Sum(4))), Sum(filter));
            var expected = new byte[length];
            PngFilter.Filter(filter, row, previous, expected, bpp);
            Assert.Equal(expected, chosen[1..].ToArray());
        }
    }
}
