namespace TFM.Imaging.Tests;

public class DecoderTests
{
    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, ImageFormat.Jpeg)]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, ImageFormat.Png)]
    [InlineData(new byte[] { (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a' }, ImageFormat.Gif)]
    [InlineData(new byte[] { (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'7', (byte)'a' }, ImageFormat.Gif)]
    [InlineData(new byte[] { (byte)'I', (byte)'I', 42, 0 }, ImageFormat.Tiff)]
    [InlineData(new byte[] { (byte)'M', (byte)'M', 0, 42 }, ImageFormat.Tiff)]
    [InlineData(new byte[] { (byte)'I', (byte)'I', 43, 0 }, ImageFormat.Tiff)]
    [InlineData(new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P' }, ImageFormat.WebP)]
    [InlineData(new byte[] { (byte)'B', (byte)'M', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 40, 0, 0, 0 }, ImageFormat.Bmp)]
    [InlineData(new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'A', (byte)'V', (byte)'E' }, ImageFormat.Unknown)]
    [InlineData(new byte[] { 0xC2, 0x89, 0x50, 0x4E, 0x47 }, ImageFormat.Unknown)]
    [InlineData(new byte[0], ImageFormat.Unknown)]
    public void DetectFormat_RecognisesSignatures(byte[] data, ImageFormat expected) =>
        Assert.Equal(expected, ImageDecoder.DetectFormat(data));

    [Fact]
    public void UnknownData_IsUnsupported()
    {
        var error = Assert.Throws<ImagingException>(() => ImageDecoder.Decode(new byte[] { 1, 2, 3 }));
        Assert.Equal(ImagingErrorKind.Unsupported, error.Kind);
        Assert.Equal(ImageFormat.Unknown, error.Format);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(-1, 1)]
    public void InvalidOptions_AreRejectedBeforeDecoding(long maxPixels, long maxBytes)
    {
        var options = new ImageDecodeOptions { MaxPixels = maxPixels, MaxDecodedBytes = maxBytes };
        Assert.Throws<ArgumentOutOfRangeException>(() => ImageDecoder.Decode(Fixtures.Load("jpeg", "grey.jpg"), options));
    }

    [Fact]
    public void ColourKey_RejectsAnUnpairedOrInvertedRange()
    {
        Assert.Throws<ArgumentException>(() => new ColourKey(1, 2, 3));
        Assert.Throws<ArgumentException>(() => new ColourKey(5, 4));
        Assert.Equal(new[] { 4, 4 }, new ColourKey(4, 4).Ranges);
    }
}
