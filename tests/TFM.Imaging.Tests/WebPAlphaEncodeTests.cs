using TFM.Imaging.WebP;
using TFM.Imaging.WebP.Lossless;

namespace TFM.Imaging.Tests;

/// <summary>
/// The encoding side of the ALPH chunk: the prediction filters, libwebp's estimate of the best
/// one, the choice of what to try at each method, and the chunk that comes out. Whether the chunk
/// is libwebp's own is <see cref="Vp8EncoderTests.WithAlpha_IsWhatLibwebpWrites"/>'s to say;
/// these pin the parts by hand.
/// </summary>
public class WebPAlphaEncodeTests
{
    private const int LosslessUnfiltered = 1;

    [Fact]
    public void Filter_WritesTheDifferenceFromEachPrediction()
    {
        // Two rows of three. The first row of every filter predicts from the left and keeps its
        // first pixel; below it the first pixel is predicted from above.
        byte[] plane = [10, 20, 40, 15, 30, 100];
        var filtered = new byte[6];

        WebPAlpha.Filter(plane, 3, 2, WebPAlpha.FilterHorizontal, filtered);
        Assert.Equal(new byte[] { 10, 10, 20, 5, 15, 70 }, filtered);

        WebPAlpha.Filter(plane, 3, 2, WebPAlpha.FilterVertical, filtered);
        Assert.Equal(new byte[] { 10, 10, 20, 5, 10, 60 }, filtered);

        // Gradient: left + above - above left, so 15 + 20 - 10 = 25 and 30 + 40 - 20 = 50.
        WebPAlpha.Filter(plane, 3, 2, WebPAlpha.FilterGradient, filtered);
        Assert.Equal(new byte[] { 10, 10, 20, 5, 5, 50 }, filtered);
    }

    [Fact]
    public void Filter_Gradient_ClampsThePredictionAndWrapsTheDifference()
    {
        // 250 + 240 - 10 = 480 clamps to 255, and 3 - 255 wraps to 4; 5 + 0 - 200 clamps to 0.
        byte[] plane = [10, 240, 250, 3, 200, 0, 5, 9];
        var filtered = new byte[8];

        WebPAlpha.Filter(plane, 2, 4, WebPAlpha.FilterGradient, filtered);

        Assert.Equal(new byte[] { 10, 230, 240, 4, 206, 0, 61, 9 }, filtered);
    }

    public static TheoryData<int, int, int> FilterShapes()
    {
        var data = new TheoryData<int, int, int>();
        foreach (int filter in new[] { WebPAlpha.FilterHorizontal, WebPAlpha.FilterVertical, WebPAlpha.FilterGradient })
        {
            foreach (var (width, height) in new[] { (1, 1), (1, 7), (7, 1), (2, 2), (17, 9), (64, 48) })
                data.Add(filter, width, height);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(FilterShapes))]
    public void Filter_IsUndoneByTheDecoder(int filter, int width, int height)
    {
        var plane = new byte[width * height];
        new Random(width * 31 + height).NextBytes(plane);
        var chunk = new byte[1 + plane.Length];
        chunk[0] = (byte)(filter << 2); // raw, filtered
        WebPAlpha.Filter(plane, width, height, filter, chunk.AsSpan(1));

        var decoded = new byte[plane.Length];
        WebPAlpha.Decode(chunk, width, height, decoded, long.MaxValue);

        Assert.Equal(plane, decoded);
    }

    [Fact]
    public void EstimateBestFilter_PicksThePredictorThatFits()
    {
        // Each column one level: only the pixel above predicts it.
        Assert.Equal(WebPAlpha.FilterVertical, WebPAlpha.EstimateBestFilter(Plane(40, 30, (x, _) => x * 97 % 256), 40, 30));

        // A steep ramp across: the pixel to the left is always 5 away, the row's mean much more.
        Assert.Equal(WebPAlpha.FilterHorizontal, WebPAlpha.EstimateBestFilter(Plane(40, 30, (x, _) => 5 * x), 40, 30));

        // A plane rising 17 a pixel both ways: left and above are each 17 out, their gradient exact.
        Assert.Equal(WebPAlpha.FilterGradient, WebPAlpha.EstimateBestFilter(Plane(8, 8, (x, y) => 17 * (x + y)), 8, 8));

        // Each row one level: the row's mean and the pixel to the left both fit, and none is first.
        Assert.Equal(WebPAlpha.FilterNone, WebPAlpha.EstimateBestFilter(Plane(40, 30, (_, y) => y * 97 % 256), 40, 30));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 40)]
    [InlineData(40, 3)]
    public void EstimateBestFilter_WithNothingToSample_IsNone(int width, int height)
    {
        // Sampling starts at the third row and column and stops before the last of each.
        var plane = new byte[width * height];
        new Random(4).NextBytes(plane);

        Assert.Equal(WebPAlpha.FilterNone, WebPAlpha.EstimateBestFilter(plane, width, height));
    }

    [Theory]
    [InlineData(16, 3, false, false)]
    [InlineData(16, 4, false, true)]
    [InlineData(17, 3, true, false)]
    [InlineData(17, 4, true, true)]
    [InlineData(192, 3, true, false)]
    [InlineData(193, 3, true, true)]
    [InlineData(256, 4, true, true)]
    public void ChooseFilter_GoesByTheNumberOfLevelsAndTheMethod(int levels, int method, bool estimates, bool triesNone)
    {
        // Columns of one level each, far from their neighbours', so the estimate, when one is
        // made, is vertical: up to 16 levels no filter is estimated; the unfiltered plane is
        // tried too from method 4, and at any method above 192 levels.
        var plane = Plane(256, 6, (x, _) => x * 37 % levels * 255 / (levels - 1));

        var (filter, tryNone) = WebPAlpha.ChooseFilter(plane, 256, 6, method);

        Assert.Equal(estimates ? WebPAlpha.FilterVertical : WebPAlpha.FilterNone, filter);
        Assert.Equal(triesNone, tryNone);
    }

    public static TheoryData<string, int, int, int> Planes()
    {
        var data = new TheoryData<string, int, int, int>();
        foreach (int method in new[] { 3, 4 })
        {
            foreach (string kind in new[] { "flat", "columns", "ramp", "slope", "noise", "two" })
            {
                data.Add(kind, 40, 30, method);
                data.Add(kind, 17, 9, method);
            }

            data.Add("noise", 1, 1, method);
            data.Add("ramp", 300, 2, method);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Planes))]
    public void Encode_DecodesToThePlane_AndIsNoLargerThanUnfiltered(string kind, int width, int height, int method)
    {
        var plane = kind switch
        {
            "flat" => Plane(width, height, (_, _) => 200),
            "columns" => Plane(width, height, (x, _) => x * 97 % 256),
            "ramp" => Plane(width, height, (x, _) => x * 255 / Math.Max(1, width - 1)),
            "slope" => Plane(width, height, (x, y) => Math.Min(255, 5 * x + 3 * y)),
            "two" => Plane(width, height, (x, y) => (x / 5 + y / 4) % 2 * 255),
            _ => Noise(width * height),
        };

        using var chunk = WebPAlpha.Encode(plane, width, height, method);

        var decoded = new byte[plane.Length];
        WebPAlpha.Decode(chunk.Written, width, height, decoded, long.MaxValue);
        Assert.Equal(plane, decoded);

        // Never larger than the plane stored as it is, and from method 4, where the unfiltered
        // plane is always tried, never larger than that compressed either.
        Assert.True(chunk.Written.Length <= 1 + plane.Length);
        if (method == 4)
        {
            using var unfiltered = new MemoryStream();
            int length = Vp8LEncoder.EncodeAlphaStream(plane, width, height, method, unfiltered);
            Assert.True(chunk.Written.Length <= 1 + length, $"{chunk.Written.Length} bytes against {1 + length} unfiltered.");
        }
    }

    [Fact]
    public void Encode_FewLevels_IsTheUnfilteredStream()
    {
        // 16 levels or fewer: libwebp tries no filter, at either method.
        var plane = Plane(40, 30, (x, y) => (x / 5 + y / 4) % 2 * 255);
        foreach (int method in new[] { 3, 4 })
        {
            using var stream = new MemoryStream();
            Vp8LEncoder.EncodeAlphaStream(plane, 40, 30, method, stream);

            using var chunk = WebPAlpha.Encode(plane, 40, 30, method);

            Assert.Equal(LosslessUnfiltered, chunk.Written[0]);
            Assert.True(chunk.Written[1..].SequenceEqual(stream.ToArray()));
        }
    }

    [Fact]
    public void Encode_KeepsTheFilterOnlyWhereItIsSmaller()
    {
        // Columns of one level each. Method 3 codes what the estimate picked, vertical, and
        // nothing else; method 4 codes the unfiltered plane as well and keeps the smaller.
        var plane = Plane(80, 56, (x, _) => x * 97 % 256);

        using var lower = WebPAlpha.Encode(plane, 80, 56, method: 3);
        using var higher = WebPAlpha.Encode(plane, 80, 56, method: 4);

        Assert.Equal(WebPAlpha.FilterVertical, WebPAlpha.FilterOf(lower.Written));
        using var unfiltered = new MemoryStream();
        int length = Vp8LEncoder.EncodeAlphaStream(plane, 80, 56, 4, unfiltered);
        var filtered = new byte[plane.Length];
        WebPAlpha.Filter(plane, 80, 56, WebPAlpha.FilterVertical, filtered);
        using var withFilter = new MemoryStream();
        int filteredLength = Vp8LEncoder.EncodeAlphaStream(filtered, 80, 56, 4, withFilter);
        Assert.Equal(1 + Math.Min(length, filteredLength), higher.Written.Length);
        Assert.Equal(filteredLength < length ? WebPAlpha.FilterVertical : WebPAlpha.FilterNone, WebPAlpha.FilterOf(higher.Written));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void Encode_Noise_IsStoredRaw(int method)
    {
        var plane = Noise(40 * 30);

        using var chunk = WebPAlpha.Encode(plane, 40, 30, method);

        Assert.Equal(0, WebPAlpha.CompressionOf(chunk.Written));
        Assert.Equal(1 + plane.Length, chunk.Written.Length);
    }

    private static byte[] Plane(int width, int height, Func<int, int, int> value)
    {
        var plane = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
                plane[y * width + x] = (byte)value(x, y);
        }

        return plane;
    }

    private static byte[] Noise(int count)
    {
        var plane = new byte[count];
        new Random(11).NextBytes(plane);
        return plane;
    }
}
