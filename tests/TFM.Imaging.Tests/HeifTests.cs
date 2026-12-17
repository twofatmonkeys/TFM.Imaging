using System.Buffers.Binary;

namespace TFM.Imaging.Tests;

/// <summary>
/// HEIC and AVIF containers against tests/fixtures/metadata: files heif_boxes.py writes box by
/// box, and one real AVIF from libavif. The container is read; the picture is never decoded.
/// </summary>
public class HeifTests
{
    private const string Folder = "metadata";

    public static TheoryData<string> Containers()
    {
        var data = new TheoryData<string>();
        foreach (var (file, entry) in Fixtures.Manifest(Folder).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (entry.GetProperty("outcome").GetString() == "container")
                data.Add(file);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Containers))]
    public void Identify_GivesTheFormatSizeAndTheContainersOwnOrientation(string file)
    {
        var bytes = Fixtures.Load(Folder, file);
        var want = Fixtures.Manifest(Folder)[file];
        var format = file.EndsWith(".avif", StringComparison.Ordinal) ? ImageFormat.Avif : ImageFormat.Heif;

        Assert.Equal(format, ImageDecoder.DetectFormat(bytes));
        var info = ImageDecoder.Identify(bytes);

        Assert.Equal(format, info.Format);
        Assert.Equal(want.GetProperty("width").GetInt32(), info.Width);
        Assert.Equal(want.GetProperty("height").GetInt32(), info.Height);
        Assert.Equal((ImageOrientation)want.GetProperty("orientation").GetInt32(), info.Orientation);
        Assert.True(ImageDecoder.TryIdentify(bytes, out _));
    }

    [Theory]
    [MemberData(nameof(Containers))]
    public void Metadata_IsFoundWhereverTheItemsLie(string file)
    {
        var bytes = Fixtures.Load(Folder, file);
        var want = Fixtures.Manifest(Folder)[file];

        var metadata = ImageDecoder.ReadMetadata(bytes);

        Assert.Equal(want.TryGetProperty("exifMake", out var make) ? make.GetString() : null, metadata.Exif?.Find("Make")?.Text);
        Assert.Equal(want.TryGetProperty("icc", out _), metadata.IccProfile is not null);
        Assert.Equal(want.TryGetProperty("xmpPacket", out _), metadata.Xmp is not null);
        Assert.Null(metadata.Iptc);

        var none = ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { Kinds = MetadataKinds.None });
        Assert.True(none.IsEmpty);

        var tiny = ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { MaxBlockBytes = 16 });
        Assert.True(tiny.IsEmpty);
    }

    [Fact]
    public void Orientation_IsTheContainers_NotTheExifItems()
    {
        var bytes = Fixtures.Load(Folder, "heic_basic.heic");

        var info = ImageDecoder.Identify(bytes);
        var exif = ImageDecoder.ReadMetadata(bytes).Exif!;

        // The EXIF item says 6; the container turns the picture a quarter anticlockwise, which is 8.
        Assert.Equal(ImageOrientation.RightTop, exif.Orientation);
        Assert.Equal(ImageOrientation.LeftBottom, info.Orientation);
        Assert.Equal(30, info.DisplayWidth);
        Assert.Equal(40, info.DisplayHeight);
        Assert.Equal(61, exif.Count);
        Assert.False(exif.Thumbnail.IsEmpty);
    }

    [Theory]
    [MemberData(nameof(Containers))]
    public void Pictures_AreNotDecoded(string file)
    {
        var bytes = Fixtures.Load(Folder, file);

        Assert.Equal(ImagingErrorKind.Unsupported, Assert.Throws<ImagingException>(() => ImageDecoder.Decode(bytes)).Kind);
        Assert.Equal(ImagingErrorKind.Unsupported, Assert.Throws<ImagingException>(() => ImageDecoder.DecodePixels(bytes)).Kind);
        Assert.Equal(ImagingErrorKind.Unsupported, Assert.Throws<ImagingException>(() => ImageRenderer.Render(bytes, new RenderOptions())).Kind);
    }

    [Theory]
    [InlineData("isom", "mp42")]
    [InlineData("qt  ", "qt  ")]
    [InlineData("M4A ", "isom")]
    public void OtherFilesOfTheSameFamily_AreNotImages(string major, string compatible)
    {
        var file = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(file, 24);
        "ftyp"u8.CopyTo(file.AsSpan(4));
        System.Text.Encoding.ASCII.GetBytes(major).CopyTo(file, 8);
        System.Text.Encoding.ASCII.GetBytes(compatible).CopyTo(file, 16);
        System.Text.Encoding.ASCII.GetBytes(compatible).CopyTo(file, 20);

        Assert.Equal(ImageFormat.Unknown, ImageDecoder.DetectFormat(file));
        Assert.False(ImageDecoder.TryIdentify(file, out _));
    }

    [Fact]
    public void BrandAmongTheCompatibleOnes_IsEnough_AndAvifWinsOverHeif()
    {
        var file = new byte[28];
        BinaryPrimitives.WriteUInt32BigEndian(file, 28);
        "ftypisom"u8.CopyTo(file.AsSpan(4));
        "mif1heicavif"u8.CopyTo(file.AsSpan(16));

        Assert.Equal(ImageFormat.Avif, ImageDecoder.DetectFormat(file));
        "xxxx"u8.CopyTo(file.AsSpan(24));
        Assert.Equal(ImageFormat.Heif, ImageDecoder.DetectFormat(file));
    }

    [Fact]
    public void ContainerWithoutWhatIdentifyNeeds_IsCorrupt()
    {
        var bytes = Fixtures.Load(Folder, "heic_basic.heic");

        // No meta box: rename it.
        var noMeta = (byte[])bytes.Clone();
        noMeta[noMeta.AsSpan().IndexOf("meta"u8)] = (byte)'x';
        AssertCorrupt(noMeta);

        // No primary item, no size, no associations: rename each box in turn.
        foreach (string box in new[] { "pitm", "ispe", "ipma", "ipco" })
        {
            var without = (byte[])bytes.Clone();
            without[without.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(box))] = (byte)'x';
            AssertCorrupt(without);
        }

        // Cut inside the meta box.
        AssertCorrupt(bytes[..200]);
    }

    [Fact]
    public void MetadataItemPointingOutsideTheFile_IsLeftOut_AndTheRestIsRead()
    {
        var bytes = Fixtures.Load(Folder, "heic_basic.heic");

        // The three iloc entries are in item order; push the EXIF item's offset past the end.
        int iloc = bytes.AsSpan().IndexOf("iloc"u8);
        int exifOffset = iloc + 4 + 4 + 2 + 2 + 14 + 2 + 2 + 2;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(exifOffset), (uint)bytes.Length + 1);

        var metadata = ImageDecoder.ReadMetadata(bytes);

        Assert.Null(metadata.Exif);
        Assert.NotNull(metadata.Xmp);
        Assert.NotNull(metadata.IccProfile);
        Assert.Equal(40, ImageDecoder.Identify(bytes).Width);
    }

    private static void AssertCorrupt(byte[] bytes)
    {
        Assert.Equal(ImagingErrorKind.Corrupt, Assert.Throws<ImagingException>(() => ImageDecoder.Identify(bytes)).Kind);
        Assert.Equal(ImagingErrorKind.Corrupt, Assert.Throws<ImagingException>(() => ImageDecoder.ReadMetadata(bytes)).Kind);
        Assert.False(ImageDecoder.TryIdentify(bytes, out _));
        Assert.False(ImageDecoder.TryReadMetadata(bytes, out _));
    }
}
