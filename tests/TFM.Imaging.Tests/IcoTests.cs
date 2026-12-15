namespace TFM.Imaging.Tests;

/// <summary>ICO fixtures from generate_ico.py: which image is chosen, AND masks, PNG entries and damage.</summary>
public class IcoTests
{
    private const string Folder = "ico";

    public static TheoryData<string> Files() => Fixtures.Files(Folder);

    [Theory]
    [MemberData(nameof(Files))]
    public void Fixture_DecodesAsTheManifestSays(string file)
    {
        var bytes = Fixtures.Load(Folder, file);
        var expect = Fixtures.Manifest(Folder)[file];
        string outcome = expect.GetProperty("outcome").GetString()!;

        Assert.Equal(ImageFormat.Ico, ImageDecoder.DetectFormat(bytes));
        if (outcome == "corrupt")
        {
            var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(bytes));
            Assert.Equal(ImagingErrorKind.Corrupt, error.Kind);
            Assert.False(ImageDecoder.TryIdentify(bytes, out _));
            return;
        }

        using var image = ImageDecoder.Decode(bytes, new ImageDecodeOptions { AllowEncoded = false });
        Assert.Equal(ImageFormat.Ico, image.Source);
        Assert.Equal(expect.GetProperty("width").GetInt32(), image.Width);
        Assert.Equal(expect.GetProperty("height").GetInt32(), image.Height);
        Assert.Equal(expect.GetProperty("hasAlpha").GetBoolean(), image.HasAlpha);
        Assert.Equal(expect.GetProperty("rgbaSha256").GetString(), Canonical.Sha256(Canonical.ToRgba(image)));

        var info = ImageDecoder.Identify(bytes);
        Assert.Equal(new ImageInfo(ImageFormat.Ico, image.Width, image.Height, ImageOrientation.TopLeft), info);
    }

    [Fact]
    public void Cursor_IsNotClaimed()
    {
        var bytes = Fixtures.Load(Folder, "rgb24_mask.ico");
        bytes[2] = 2;

        Assert.Equal(ImageFormat.Unknown, ImageDecoder.DetectFormat(bytes));
    }

    [Fact]
    public void EmptyDirectory_IsNotClaimed()
    {
        var bytes = Fixtures.Load(Folder, "rgb24_mask.ico");
        bytes[4] = 0;
        bytes[5] = 0;

        Assert.Equal(ImageFormat.Unknown, ImageDecoder.DetectFormat(bytes));
    }

    [Fact]
    public void PixelLimit_AppliesToTheChosenImage()
    {
        var bytes = Fixtures.Load(Folder, "choose_largest_deepest.ico");

        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(bytes, new ImageDecodeOptions { MaxPixels = 9 * 6 - 1 }));

        Assert.Equal(ImagingErrorKind.LimitExceeded, error.Kind);
    }
}
