using TFM.Imaging.WebP.Lossy;

namespace TFM.Imaging.Tests;

/// <summary>
/// The lossy encoder's RGB to YUV import when the image has an alpha plane: chroma averaged
/// weighted by alpha, and libwebp's clean-up of transparent areas. That the planes are libwebp's
/// own shows in the frames (<see cref="Vp8EncoderTests.WithAlpha_IsWhatLibwebpWrites"/>);
/// these pin the behaviour by hand.
/// </summary>
public class Vp8EncoderYuvTests
{
    private sealed record Planes(byte[] Y, byte[] U, byte[] V);

    private static Planes Convert(byte[] rgb, byte[] alpha, int width, int height)
    {
        int uvCount = ((width + 1) >> 1) * ((height + 1) >> 1);
        var planes = new Planes(new byte[width * height], new byte[uvCount], new byte[uvCount]);
        Vp8EncoderYuv.Convert(rgb, alpha, width, height, planes.Y, planes.U, planes.V);
        return planes;
    }

    private static byte[] Filled(int count, byte value)
    {
        var plane = new byte[count];
        plane.AsSpan().Fill(value);
        return plane;
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(7, 5)]
    [InlineData(16, 16)]
    [InlineData(33, 18)]
    public void Convert_OpaquePlane_IsTheConversionWithoutOne(int width, int height)
    {
        var rgb = Vp8EncoderTests.PhotoRgb(width, height, seed: 3);

        var without = Convert(rgb, [], width, height);
        var with = Convert(rgb, Filled(width * height, 255), width, height);

        Assert.Equal(without.Y, with.Y);
        Assert.Equal(without.U, with.U);
        Assert.Equal(without.V, with.V);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(1, 1)]
    public void Convert_PartlyTransparentBlock_TakesItsChromaFromWhatShows(int width, int height)
    {
        // Saturated red wherever a pixel shows, saturated blue hidden under alpha 0 beside it.
        // Unweighted, the average would be purple; weighted, it is the red's chroma, as an
        // all red image gives (within 1: libwebp divides by the summed alpha with a 19-bit
        // reciprocal).
        int count = width * height;
        var rgb = new byte[count * 3];
        var red = new byte[count * 3];
        var alpha = new byte[count];
        for (int i = 0; i < count; i++)
        {
            bool shows = i % 2 == 0;
            alpha[i] = (byte)(shows ? 200 : 0);
            rgb[3 * i] = (byte)(shows ? 255 : 0);
            rgb[3 * i + 2] = (byte)(shows ? 0 : 255);
            red[3 * i] = 255;
        }

        var weighted = Convert(rgb, alpha, width, height);
        var allRed = Convert(red, [], width, height);
        var unweighted = Convert(rgb, [], width, height);

        for (int i = 0; i < weighted.U.Length; i++)
        {
            // A 1 x 1 image, or the lone corner of a 3 x 3, has no hidden pixel to ignore.
            Assert.InRange(weighted.U[i] - allRed.U[i], -1, 1);
            Assert.InRange(weighted.V[i] - allRed.V[i], -1, 1);
        }

        if (count > 1)
        {
            Assert.True(Math.Abs(unweighted.U[0] - allRed.U[0]) > 40, "The plain average should have mixed the blue in.");
            Assert.True(Math.Abs(unweighted.V[0] - allRed.V[0]) > 40);
        }
    }

    [Fact]
    public void Convert_WeighsEachPixelByItsAlpha()
    {
        // White at alpha 255 beside black at alpha 85, both rows: the weighted mean is three
        // quarters white, lighter than the half and half of the plain average and of equal alphas.
        byte[] rgb = [255, 255, 255, 0, 0, 0, 255, 255, 255, 0, 0, 0];
        var yellowish = (byte[])rgb.Clone();
        for (int i = 0; i < 4; i++)
            yellowish[3 * i + 2] = 0; // drop blue so chroma moves with the mix

        var weighted = Convert(yellowish, [255, 85, 255, 85], 2, 2);
        var even = Convert(yellowish, [128, 128, 128, 128], 2, 2);
        var plain = Convert(yellowish, [], 2, 2);

        // Equal alphas weigh nothing differently (within the reciprocal's rounding).
        Assert.InRange(even.U[0] - plain.U[0], -1, 1);
        Assert.InRange(even.V[0] - plain.V[0], -1, 1);

        // More yellow in the mix: U falls further below 128 and V rises further above it.
        Assert.True(weighted.U[0] < plain.U[0] - 8, $"U {weighted.U[0]} weighted, {plain.U[0]} plain.");
        Assert.True(weighted.V[0] > plain.V[0], $"V {weighted.V[0]} weighted, {plain.V[0]} plain.");
    }

    [Fact]
    public void Convert_LumaOfVisiblePixels_IsUntouched()
    {
        const int width = 37, height = 21;
        var rgb = Vp8EncoderTests.PhotoRgb(width, height, seed: 8);
        var alpha = new byte[width * height];
        new Random(2).NextBytes(alpha);

        var with = Convert(rgb, alpha, width, height);
        var without = Convert(rgb, [], width, height);

        for (int i = 0; i < alpha.Length; i++)
        {
            if (alpha[i] != 0)
                Assert.Equal(without.Y[i], with.Y[i]);
        }
    }

    [Fact]
    public void Cleanup_PartlyTransparentBlock_GivesHiddenPixelsTheMeanLumaOfTheRest()
    {
        // One 8 x 8 block: luma 10, 20, 30, ... across each row, the left half hidden. The
        // visible columns hold 50 to 80, mean 65.
        const int size = 8;
        var y = new byte[size * size];
        var alpha = new byte[size * size];
        for (int i = 0; i < y.Length; i++)
        {
            y[i] = (byte)(10 * (i % size + 1));
            alpha[i] = (byte)(i % size < 4 ? 0 : 9);
        }

        var u = Filled(16, 100);
        var v = Filled(16, 150);
        Vp8EncoderYuv.CleanupTransparentArea(alpha, size, size, y, u, v);

        for (int i = 0; i < y.Length; i++)
            Assert.Equal(i % size < 4 ? 65 : 10 * (i % size + 1), y[i]);
        Assert.All(u, value => Assert.Equal(100, value));
        Assert.All(v, value => Assert.Equal(150, value));
    }

    [Fact]
    public void Cleanup_TransparentBlocks_AreFlattenedToTheFirstOfTheirRun()
    {
        // 32 x 8, four blocks: transparent, transparent, opaque, transparent. The second takes
        // the first's top-left luma and chroma; the fourth starts a run of its own.
        const int width = 32, height = 8;
        var y = new byte[width * height];
        var u = new byte[16 * 4];
        var v = new byte[16 * 4];
        var alpha = new byte[width * height];
        for (int i = 0; i < y.Length; i++)
        {
            y[i] = (byte)(i * 7 + 1);
            alpha[i] = (byte)(i % width / 8 == 2 ? 255 : 0);
        }

        for (int i = 0; i < u.Length; i++)
        {
            u[i] = (byte)(i * 5 + 3);
            v[i] = (byte)(i * 11 + 2);
        }

        var before = (Y: (byte[])y.Clone(), U: (byte[])u.Clone(), V: (byte[])v.Clone());
        Vp8EncoderYuv.CleanupTransparentArea(alpha, width, height, y, u, v);

        for (int row = 0; row < height; row++)
        {
            for (int x = 0; x < width; x++)
            {
                int block = x / 8;
                byte expected = block switch
                {
                    0 or 1 => before.Y[0],
                    2 => before.Y[row * width + x],
                    _ => before.Y[24],
                };
                Assert.Equal(expected, y[row * width + x]);
            }
        }

        for (int row = 0; row < 4; row++)
        {
            for (int x = 0; x < 16; x++)
            {
                int block = x / 4;
                Assert.Equal(block switch { 0 or 1 => before.U[0], 2 => before.U[row * 16 + x], _ => before.U[12] }, u[row * 16 + x]);
                Assert.Equal(block switch { 0 or 1 => before.V[0], 2 => before.V[row * 16 + x], _ => before.V[12] }, v[row * 16 + x]);
            }
        }
    }

    [Fact]
    public void Cleanup_PartBlocksAtTheEdges_AreSmoothedNotFlattened()
    {
        // 11 x 10, all transparent but for the last pixel of the first row and of the last row.
        // Only the whole block is flattened; the strips right of and below it are left as they
        // are where nothing shows, and smoothed where something does.
        const int width = 11, height = 10;
        var y = new byte[width * height];
        for (int i = 0; i < y.Length; i++)
            y[i] = (byte)(i + 1);
        var alpha = new byte[width * height];
        alpha[width - 1] = 255;
        alpha[^1] = 255;
        var before = (byte[])y.Clone();
        var u = Filled(6 * 5, 90);
        var v = Filled(6 * 5, 91);

        Vp8EncoderYuv.CleanupTransparentArea(alpha, width, height, y, u, v);

        for (int row = 0; row < height; row++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = row * width + x;
                byte expected = (x < 8, row < 8) switch
                {
                    (true, true) => before[0],                 // the whole block, flattened
                    (false, true) => before[width - 1],        // right strip: its one visible pixel's luma
                    (true, false) => before[i],                // bottom strip: nothing shows, nothing moves
                    _ => before[^1],                           // corner: its one visible pixel's luma
                };
                Assert.Equal(expected, y[i]);
            }
        }
    }

    [Fact]
    public void Convert_FullyTransparentImage_IsOneFlatColourPerRowOfBlocks()
    {
        const int width = 24, height = 16;
        var rgb = Vp8EncoderTests.PhotoRgb(width, height, seed: 6);

        var planes = Convert(rgb, new byte[width * height], width, height);

        for (int band = 0; band < 2; band++)
        {
            var luma = planes.Y.AsSpan(band * 8 * width, 8 * width).ToArray();
            Assert.All(luma, value => Assert.Equal(luma[0], value));
            var chroma = planes.U.AsSpan(band * 4 * 12, 4 * 12).ToArray();
            Assert.All(chroma, value => Assert.Equal(chroma[0], value));
        }
    }

    [Fact]
    public void Encode_AlphaPlaneOfTheWrongLength_Throws()
    {
        Assert.Throws<ArgumentException>(() => Vp8Encoder.Encode(new byte[12], new byte[3], 2, 2, 75, 3));
    }
}
