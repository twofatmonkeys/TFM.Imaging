using TFM.Imaging.Gif;

namespace TFM.Imaging.Tests;

/// <summary>Packing indices to less than a byte each: the vector path must give the scalar path's bytes at every row length.</summary>
public class GifPackTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 3)]
    [InlineData(4, 15)]
    [InlineData(4, 255)]
    public void Pack_VectorMatchesScalar_AtEveryLength(int depth, int maxIndex)
    {
        // An index too large for the depth cannot reach a kept image, but both paths must still
        // treat it alike, so one case packs whole bytes at 4 bits.
        var random = new Random(depth * 100 + maxIndex);
        int perByte = 8 / depth;
        for (int count = 0; count <= 70; count++)
        {
            var indices = new byte[count];
            for (int i = 0; i < count; i++)
                indices[i] = (byte)random.Next(maxIndex + 1);

            int stride = (count + perByte - 1) / perByte;
            var expected = new byte[stride + 8];
            var actual = new byte[stride + 8];
            expected.AsSpan().Fill(0xA5);
            actual.AsSpan().Fill(0xA5);
            GifRowWriter.Pack(indices, expected.AsSpan(0, stride), depth, vectorised: false);
            GifRowWriter.Pack(indices, actual.AsSpan(0, stride), depth, vectorised: true);

            Assert.Equal(expected, actual);
            if (maxIndex < 1 << depth)
            {
                for (int i = 0; i < count; i++)
                    Assert.Equal(indices[i], (expected[i / perByte] >> (8 - depth * (i % perByte + 1))) & ((1 << depth) - 1));
            }
        }
    }
}
