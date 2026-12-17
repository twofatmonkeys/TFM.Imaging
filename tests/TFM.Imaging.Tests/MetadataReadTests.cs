namespace TFM.Imaging.Tests;

/// <summary>
/// <see cref="ImageDecoder.ReadMetadata"/> walks the same containers as decoding, so it is checked
/// against what decoding reports for every fixture, and against the manifests for what they record.
/// </summary>
public class MetadataReadTests
{
    public static TheoryData<string, string> DecodableFixtures() => IdentifyTests.DecodableFixtures();

    [Theory]
    [MemberData(nameof(DecodableFixtures))]
    public void Exif_IsWhatDecodeReports(string folder, string file)
    {
        var bytes = Fixtures.Load(folder, file);
        using var image = ImageDecoder.Decode(bytes);

        var metadata = ImageDecoder.ReadMetadata(bytes);

        Assert.Equal(image.Exif?.Count, metadata.Exif?.Count);
        Assert.Equal(image.Exif?.Orientation, metadata.Exif?.Orientation);
        Assert.Equal(image.Exif is null, metadata.Exif is null);
        if (image.Exif is not null)
            Assert.Equal(image.Exif.Select(e => e.ToString()), metadata.Exif!.Select(e => e.ToString()));
    }

    [Theory]
    [InlineData("orientation")]
    public void Orientation_IsReadFromEveryContainer(string folder)
    {
        var formats = new HashSet<ImageFormat>();
        foreach (var (file, entry) in Fixtures.Manifest(folder))
        {
            if (!entry.TryGetProperty("orientation", out var orientation))
                continue;

            var bytes = Fixtures.Load(folder, file);
            var metadata = ImageDecoder.ReadMetadata(bytes);

            Assert.Equal((ImageOrientation)orientation.GetInt32(), metadata.Exif?.Orientation ?? ImageOrientation.TopLeft);
            if (metadata.Exif is not null)
                formats.Add(ImageDecoder.DetectFormat(bytes));
        }

        Assert.Equal([ImageFormat.Jpeg, ImageFormat.Png, ImageFormat.Tiff, ImageFormat.WebP], formats.Order());
    }

    [Fact]
    public void Kinds_ChooseWhatIsRead()
    {
        var bytes = Fixtures.Load("jpeg", "exif_first_camera.jpg");

        var all = ImageDecoder.ReadMetadata(bytes).Exif!;
        var general = ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { Kinds = MetadataKinds.Exif }).Exif!;
        var gps = ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { Kinds = MetadataKinds.Gps }).Exif!;
        var none = ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { Kinds = MetadataKinds.None });

        Assert.Contains(all, e => e.Directory == ExifDirectory.Gps);
        Assert.Contains(all, e => e.Directory == ExifDirectory.Primary);

        Assert.DoesNotContain(general, e => e.Directory == ExifDirectory.Gps);
        Assert.False(general.TryGetGpsPosition(out _, out _));
        Assert.Equal("Acme", general.Find("Make")!.Text);

        Assert.All(gps, e => Assert.Equal(ExifDirectory.Gps, e.Directory));
        Assert.True(gps.TryGetGpsPosition(out double latitude, out double longitude));
        Assert.Equal(51.5074, latitude, 4);
        Assert.Equal(-0.1277, longitude, 4);

        Assert.Equal(all.Count, general.Count + gps.Count);
        Assert.True(none.IsEmpty);
        Assert.Same(ImageMetadata.Empty, none);
    }

    [Fact]
    public void BlockOverTheLimit_IsLeftOut()
    {
        var bytes = Fixtures.Load("jpeg", "exif_first_camera.jpg");

        var metadata = ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { MaxBlockBytes = 16 });

        Assert.True(metadata.IsEmpty);
        Assert.Throws<ArgumentOutOfRangeException>(() => ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { MaxBlockBytes = 0 }));
    }

    [Fact]
    public void FormatsWithoutMetadata_GiveEmpty()
    {
        foreach (string folder in new[] { "gif", "bmp", "ico" })
        {
            string file = Fixtures.Manifest(folder).Keys.Order().First(f => ImageDecoder.TryIdentify(Fixtures.Load(folder, f), out _));
            Assert.True(ImageDecoder.ReadMetadata(Fixtures.Load(folder, file)).IsEmpty);
        }
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 })]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF })]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0 })]
    [InlineData(new byte[] { (byte)'I', (byte)'I', 42, 0, 0xFF, 0xFF, 0xFF, 0x7F })]
    public void WhatIsNotAnImage_Throws_AndTryReturnsFalse(byte[] bytes)
    {
        Assert.Throws<ImagingException>(() => ImageDecoder.ReadMetadata(bytes));
        Assert.False(ImageDecoder.TryReadMetadata(bytes, out var metadata));
        Assert.Null(metadata);
    }

    [Fact]
    public void TiffThisLibraryDoesNotDecode_StillGivesItsMetadata()
    {
        // A directory with only a Make entry: no image to decode, but tags to read.
        var tiff = new byte[40];
        "II"u8.CopyTo(tiff);
        tiff[2] = 42;
        tiff[4] = 8;
        tiff[8] = 1;
        tiff[10] = 0x0F;
        tiff[11] = 0x01;
        tiff[12] = 2;
        tiff[14] = 4;
        "Acm\0"u8.CopyTo(tiff.AsSpan(18));

        Assert.Throws<ImagingException>(() => ImageDecoder.Identify(tiff));
        Assert.Equal("Acm", ImageDecoder.ReadMetadata(tiff).Exif!.Find("Make")!.Text);
    }
}
