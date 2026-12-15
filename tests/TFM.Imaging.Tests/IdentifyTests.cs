namespace TFM.Imaging.Tests;

/// <summary>
/// <see cref="ImageDecoder.Identify"/> reads headers only, so it is checked against what decoding
/// gives: every fixture the manifests say decodes (or is handed back encoded) must identify with
/// the manifest's size, and with the orientation its EXIF records.
/// </summary>
public class IdentifyTests
{
    private static readonly string[] Identifiable = ["decoded", "encoded", "lossy"];

    public static TheoryData<string, string> DecodableFixtures()
    {
        var data = new TheoryData<string, string>();
        foreach (var (folder, file) in Fixtures.All())
        {
            var entry = Fixtures.Manifest(folder)[file];
            if (Identifiable.Contains(entry.GetProperty("outcome").GetString()) && entry.TryGetProperty("width", out _) &&
                ImageDecoder.DetectFormat(Fixtures.Load(folder, file)) != ImageFormat.Unknown)
            {
                data.Add(folder, file);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(DecodableFixtures))]
    public void Identify_MatchesTheManifest(string folder, string file)
    {
        var bytes = Fixtures.Load(folder, file);
        var expect = Fixtures.Manifest(folder)[file];

        var info = ImageDecoder.Identify(bytes);

        Assert.Equal(ImageDecoder.DetectFormat(bytes), info.Format);
        Assert.Equal(expect.GetProperty("width").GetInt32(), info.Width);
        Assert.Equal(expect.GetProperty("height").GetInt32(), info.Height);

        int? orientation = expect.TryGetProperty("orientation", out var o) ? o.GetInt32()
            : expect.TryGetProperty("exif", out var exif) && exif.TryGetProperty("Orientation", out var e) ? e.GetInt32()
            : null;
        if (orientation is not null)
            Assert.Equal((ImageOrientation)orientation, info.Orientation);

        Assert.True(ImageDecoder.TryIdentify(bytes, out var again));
        Assert.Equal(info, again);
    }

    [Theory]
    [MemberData(nameof(DecodableFixtures))]
    public void Identify_AgreesWithDecode(string folder, string file)
    {
        var bytes = Fixtures.Load(folder, file);
        var info = ImageDecoder.Identify(bytes);
        using var image = ImageDecoder.Decode(bytes);

        Assert.Equal(image.Width, info.Width);
        Assert.Equal(image.Height, info.Height);
        Assert.Equal(image.Exif?.Orientation ?? ImageOrientation.TopLeft, info.Orientation);
    }

    [Fact]
    public void Identify_DoesNotApplyLimits()
    {
        // The pixel limit belongs to decoding; Identify reports the size so a caller can refuse it.
        var bytes = Fixtures.Load("png", "filter_none_rgb8.png");
        var tiny = new ImageDecodeOptions { MaxPixels = 1 };

        var info = ImageDecoder.Identify(bytes);

        Assert.True(info.PixelCount > 1);
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(bytes, tiny));
        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 })]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF })]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })]
    public void Identify_RejectsWhatIsNotAnImage(byte[] bytes)
    {
        Assert.Throws<ImagingException>(() => ImageDecoder.Identify(bytes));
        Assert.False(ImageDecoder.TryIdentify(bytes, out var info));
        Assert.Null(info);
    }

    [Theory]
    [InlineData(ImageOrientation.TopLeft, false, 40, 30)]
    [InlineData(ImageOrientation.TopRight, false, 40, 30)]
    [InlineData(ImageOrientation.BottomRight, false, 40, 30)]
    [InlineData(ImageOrientation.BottomLeft, false, 40, 30)]
    [InlineData(ImageOrientation.LeftTop, true, 30, 40)]
    [InlineData(ImageOrientation.RightTop, true, 30, 40)]
    [InlineData(ImageOrientation.RightBottom, true, 30, 40)]
    [InlineData(ImageOrientation.LeftBottom, true, 30, 40)]
    public void ImageInfo_DisplaySize_FollowsTheOrientation(ImageOrientation orientation, bool swaps, int displayWidth, int displayHeight)
    {
        var info = new ImageInfo(ImageFormat.Jpeg, 40, 30, orientation);

        Assert.Equal(swaps, info.SwapsAxes);
        Assert.Equal(displayWidth, info.DisplayWidth);
        Assert.Equal(displayHeight, info.DisplayHeight);
        Assert.Equal(1200, info.PixelCount);
    }
}
