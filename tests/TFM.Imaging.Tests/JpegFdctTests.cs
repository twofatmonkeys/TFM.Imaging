using TFM.Imaging.Jpeg;

namespace TFM.Imaging.Tests;

/// <summary>
/// The vector form of the forward DCT and of the quantiser must give the scalar form's
/// coefficients (libjpeg-turbo's) for every block and table.
/// </summary>
public class JpegFdctTests
{
    /// <summary>Both vector widths of the column pass, whichever of them production picks on this machine.</summary>
    [Theory]
    [InlineData(8, 4)]
    [InlineData(13, 4)]
    [InlineData(8, 8)]
    [InlineData(13, 8)]
    public void ForwardQuantise_VectorMatchesScalar(int stride, int columns)
    {
        var random = new Random(stride);
        var table = new byte[64];
        var divisors = new uint[JpegFdct.DivisorsLength];
        var samples = new byte[7 * stride + 8];
        var work = new int[64];
        for (int round = 0; round < 4000; round++)
        {
            // Every table value turns up, with the smallest (quality 100) and the largest often.
            for (int i = 0; i < 64; i++)
                table[i] = (round % 4) switch { 0 => 1, 1 => 255, _ => (byte)random.Next(1, 256) };
            JpegFdct.Divisors(table, divisors);
            Fill(random, samples, round);

            // Guard values after each block show a store that runs past it.
            var expected = Guarded();
            ulong expectedNonZero = JpegFdct.ForwardQuantise(samples, stride, divisors, work, expected.AsSpan(0, 64), columns: 1);
            var actual = Guarded();
            ulong actualNonZero = JpegFdct.ForwardQuantise(samples, stride, divisors, work, actual.AsSpan(0, 64), columns);

            Assert.True(expected.AsSpan().SequenceEqual(actual), $"coefficients, round {round}");
            Assert.Equal(expectedNonZero, actualNonZero);
            for (int i = 0; i < 64; i++)
                Assert.Equal(expected[i] != 0, (expectedNonZero >> i & 1) != 0);
        }
    }

    /// <summary>
    /// The coefficients the quantiser gives are the DCT's divided by the table value times 8,
    /// rounded half away from zero as jcdctmgr.c rounds, at the two ends of the table's range.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(255)]
    [InlineData(16)]
    [InlineData(99)]
    public void ForwardQuantise_OfAFlatBlock_IsItsLevelOverTheDivisor(int tableValue)
    {
        var table = new byte[64];
        table.AsSpan().Fill((byte)tableValue);
        var divisors = new uint[JpegFdct.DivisorsLength];
        JpegFdct.Divisors(table, divisors);
        var samples = new byte[64];
        var work = new int[64];
        var output = new short[64];
        foreach (int columns in new[] { 1, 4, 8 })
        {
            for (int level = 0; level < 256; level++)
            {
                samples.AsSpan().Fill((byte)level);
                ulong nonZero = JpegFdct.ForwardQuantise(samples, 8, divisors, work, output, columns);

                // A flat block has only a DC term: 64 samples of (level - 128), over 8.
                int dc = (level - 128) * 64;
                int divisor = tableValue * 8;
                int quantised = (Math.Abs(dc) + divisor / 2) / divisor * Math.Sign(dc);
                Assert.Equal(quantised, output[0]);
                Assert.Equal(quantised != 0 ? 1UL : 0UL, nonZero);
                Assert.True(output.AsSpan(1).IndexOfAnyExcept((short)0) < 0, $"level {level}");
            }
        }
    }

    /// <summary>
    /// The block layout keeps the rows and holds each row's columns as 0, 4, 2, 6, 1, 3, 5, 7; the
    /// two tables that tell the Huffman coder so must agree with that and with each other.
    /// </summary>
    [Fact]
    public void LayoutTables_FollowTheZigzagOrder()
    {
        int[] columns = [0, 4, 2, 6, 1, 3, 5, 7];
        for (int k = 0; k < 64; k++)
        {
            int place = JpegFdct.ZigzagToLayout[k];
            Assert.Equal(JpegDecoder.NaturalOrder[k], place / 8 * 8 + columns[place % 8]);
            Assert.Equal(k, JpegFdct.LayoutToZigzag[place]);
        }
    }

    /// <summary>Random samples; some rounds use only 0 and 255, which reach the largest coefficients, or one level.</summary>
    private static void Fill(Random random, byte[] samples, int round)
    {
        random.NextBytes(samples);
        switch (round % 5)
        {
            case 3:
                for (int i = 0; i < samples.Length; i++)
                    samples[i] = (byte)(samples[i] < 128 ? 0 : 255);
                break;
            case 4:
                samples.AsSpan().Fill(samples[0]);
                break;
        }
    }

    private static short[] Guarded()
    {
        var buffer = new short[64 + 8];
        buffer.AsSpan(64).Fill(0x5A5A);
        return buffer;
    }
}
