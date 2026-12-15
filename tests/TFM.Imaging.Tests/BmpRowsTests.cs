using TFM.Imaging.Bmp;

namespace TFM.Imaging.Tests;

/// <summary>
/// The vector and scalar forms of the BMP row conversions must agree, at every width around the
/// vector steps (5 pixels for BGR, 4 and 16 for BGRA), since each ends in a scalar tail.
/// </summary>
public class BmpRowsTests
{
    public static TheoryData<int> Widths()
    {
        var data = new TheoryData<int>();
        for (int width = 0; width <= 70; width++)
            data.Add(width);
        return data;
    }

    [Theory]
    [MemberData(nameof(Widths))]
    public void BgrToRgb_VectorAndScalarAgree(int width)
    {
        var row = Noise(width * 3 + 3, width);
        var vector = Filled(width * 3 + 7);
        var scalar = Filled(width * 3 + 7);

        BmpRows.BgrToRgb(row, vector, width, vectorised: true);
        BmpRows.BgrToRgb(row, scalar, width, vectorised: false);

        Assert.Equal(scalar, vector);
        for (int x = 0; x < width; x++)
            Assert.Equal((row[3 * x + 2], row[3 * x + 1], row[3 * x]), (scalar[3 * x], scalar[3 * x + 1], scalar[3 * x + 2]));
        Assert.All(scalar[(width * 3)..], b => Assert.Equal(0xEE, b));
    }

    [Theory]
    [MemberData(nameof(Widths))]
    public void BgraToRgb_VectorAndScalarAgree(int width)
    {
        var row = Noise(width * 4 + 4, width + 100);
        var vector = Filled(width * 3 + 7);
        var scalar = Filled(width * 3 + 7);
        var vectorAlpha = Filled(width + 5);
        var scalarAlpha = Filled(width + 5);

        BmpRows.BgraToRgb(row, vector, vectorAlpha, width, vectorised: true);
        BmpRows.BgraToRgb(row, scalar, scalarAlpha, width, vectorised: false);

        Assert.Equal(scalar, vector);
        Assert.Equal(scalarAlpha, vectorAlpha);
        for (int x = 0; x < width; x++)
        {
            Assert.Equal((row[4 * x + 2], row[4 * x + 1], row[4 * x]), (scalar[3 * x], scalar[3 * x + 1], scalar[3 * x + 2]));
            Assert.Equal(row[4 * x + 3], scalarAlpha[x]);
        }

        Assert.All(scalar[(width * 3)..], b => Assert.Equal(0xEE, b));
        Assert.All(scalarAlpha[width..], b => Assert.Equal(0xEE, b));
    }

    [Theory]
    [MemberData(nameof(Widths))]
    public void BgraToRgb_WithoutAlpha_WritesOnlyColour(int width)
    {
        var row = Noise(width * 4, width + 200);
        var vector = Filled(width * 3);
        var scalar = Filled(width * 3);

        BmpRows.BgraToRgb(row, vector, [], width, vectorised: true);
        BmpRows.BgraToRgb(row, scalar, [], width, vectorised: false);

        Assert.Equal(scalar, vector);
    }

    private static byte[] Noise(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static byte[] Filled(int length)
    {
        var data = new byte[length];
        Array.Fill(data, (byte)0xEE);
        return data;
    }
}
