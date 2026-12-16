using TFM.Imaging.Jpeg;

namespace TFM.Imaging.Tests;

/// <summary>
/// The vector 8x8 inverse DCT must give the scalar one's samples (libjpeg-turbo's) for every
/// block: sparse and full, ordinary and far out of range, where it hands over to the scalar code.
/// </summary>
public class JpegIdctTests
{
    [Theory]
    [InlineData(8)]
    [InlineData(11)]
    public void Idct8x8_VectorMatchesScalar(int stride)
    {
        var random = new Random(stride);
        var coef = new short[64];
        var quant = new ushort[64];
        for (int round = 0; round < 30000; round++)
        {
            // Quantisation tables from all ones to the 8-bit and 16-bit limits.
            for (int i = 0; i < 64; i++)
                quant[i] = (round % 5) switch { 0 => 1, 1 => 255, 2 => (ushort)random.Next(1, 256), 3 => (ushort)random.Next(1, 40), _ => (ushort)random.Next(1, 65536) };

            // Only a DC term, a few low frequencies, a full block; small values and the whole range.
            Array.Clear(coef);
            int filled = (round % 7) switch { 0 => 1, 1 => 3, 2 => 10, 3 => 20, _ => 64 };
            int spread = (round % 4) switch { 0 => 8, 1 => 60, 2 => 1024, _ => 32767 };
            for (int i = 0; i < filled; i++)
                coef[filled == 64 ? i : JpegDecoder.NaturalOrder[i]] = (short)random.Next(-spread, spread + 1);
            if (round % 11 == 0)
                coef[random.Next(64)] = round % 2 == 0 ? short.MinValue : short.MaxValue;

            // Filled so that a store outside the block shows.
            var expected = new byte[7 * stride + 8 + 16];
            var actual = new byte[7 * stride + 8 + 16];
            expected.AsSpan().Fill(0xA5);
            actual.AsSpan().Fill(0xA5);
            JpegIdct.Idct8x8(coef, quant, expected, stride, vectorised: false);
            JpegIdct.Idct8x8(coef, quant, actual, stride, vectorised: true);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"round {round}");
        }
    }

    /// <summary>The reduced IDCTs, which decoding at a half and a quarter of the size uses.</summary>
    [Theory]
    [InlineData(4, 4)]
    [InlineData(4, 7)]
    [InlineData(2, 2)]
    [InlineData(2, 5)]
    public void ReducedIdct_VectorMatchesScalar(int size, int stride)
    {
        var random = new Random(100 * size + stride);
        var coef = new short[64];
        var quant = new ushort[64];
        for (int round = 0; round < 30000; round++)
        {
            for (int i = 0; i < 64; i++)
                quant[i] = (round % 5) switch { 0 => 1, 1 => 255, 2 => (ushort)random.Next(1, 256), 3 => (ushort)random.Next(1, 40), _ => (ushort)random.Next(1, 65536) };

            Array.Clear(coef);
            int filled = (round % 7) switch { 0 => 1, 1 => 3, 2 => 10, 3 => 20, _ => 64 };
            int spread = (round % 4) switch { 0 => 8, 1 => 60, 2 => 1024, _ => 32767 };
            for (int i = 0; i < filled; i++)
                coef[filled == 64 ? i : JpegDecoder.NaturalOrder[i]] = (short)random.Next(-spread, spread + 1);
            if (round % 11 == 0)
                coef[random.Next(64)] = round % 2 == 0 ? short.MinValue : short.MaxValue;

            // Terms only where the reduced transforms do not look: the result is the DC term's.
            if (round % 13 == 0)
            {
                Array.Clear(coef);
                coef[0] = (short)random.Next(-1024, 1024);
                coef[4] = coef[32] = coef[36] = (short)random.Next(-spread, spread + 1);
            }

            var expected = new byte[(size - 1) * stride + size + 16];
            var actual = new byte[(size - 1) * stride + size + 16];
            expected.AsSpan().Fill(0xA5);
            actual.AsSpan().Fill(0xA5);
            if (size == 4)
            {
                JpegIdct.Idct4x4(coef, quant, expected, stride, vectorised: false);
                JpegIdct.Idct4x4(coef, quant, actual, stride, vectorised: true);
            }
            else
            {
                JpegIdct.Idct2x2(coef, quant, expected, stride, vectorised: false);
                JpegIdct.Idct2x2(coef, quant, actual, stride, vectorised: true);
            }

            Assert.True(expected.AsSpan().SequenceEqual(actual), $"round {round}");
        }
    }

    /// <summary>A block of one level decodes to that level, whichever path takes it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Idct8x8_OfADcTermAlone_IsFlat(bool vectorised)
    {
        var coef = new short[64];
        var quant = new ushort[64];
        quant.AsSpan().Fill(1);
        var output = new byte[64];
        for (int level = 0; level < 256; level++)
        {
            // The DC term of a flat block is eight times its level less 128.
            coef[0] = (short)(8 * (level - 128));
            JpegIdct.Idct8x8(coef, quant, output, 8, vectorised);
            Assert.True(output.AsSpan().IndexOfAnyExcept((byte)level) < 0, $"level {level}");
        }
    }
}
