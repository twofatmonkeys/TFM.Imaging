using System.Buffers.Binary;
using TFM.Imaging.Iptc;

namespace TFM.Imaging.Tests;

/// <summary>
/// <see cref="MetadataRewriter"/>: metadata is replaced or removed and the picture is not
/// touched. "Not touched" is checked on the bytes: a JPEG from its first scan on, a PNG's image
/// data chunks, a WebP's image chunks must be the source's exactly.
/// </summary>
public class MetadataRewriteTests
{
    private const string Folder = "metadata";

    public static TheoryData<string> Sources() =>
    [
        "written.jpg", "written.png", "written_lossy.webp", "written_lossless.webp", "written_alpha.webp",
        "exif_rich_le.jpg", "exif_rich_be.png", "exif_rich_le.webp", "icc_big.jpg", "icc_srgb.png", "icc_srgb.webp",
        "xmp.jpg", "xmp_extended.jpg", "xmp_compressed.png", "xmp.webp", "iptc.jpg", "iptc_big.jpg", "iptc_raw_profile.png"
    ];

    [Theory]
    [MemberData(nameof(Sources))]
    public void Strip_RemovesEverything_AndLeavesThePictureByteForByte(string name)
    {
        byte[] source = Source(name);
        Assert.False(ImageDecoder.ReadMetadata(source).IsEmpty);

        byte[] stripped = MetadataRewriter.Strip(source);

        Assert.True(ImageDecoder.ReadMetadata(stripped).IsEmpty);
        Assert.Equal(PictureBytes(source), PictureBytes(stripped));
        Assert.True(stripped.Length < source.Length);
        Assert.Equal(stripped, MetadataRewriter.Strip(stripped));
        Assert.Equal(stripped, MetadataRewriter.Rewrite(source, ImageMetadata.Empty));

        var before = ImageDecoder.Identify(source);
        var after = ImageDecoder.Identify(stripped);
        Assert.Equal((before.Format, before.Width, before.Height), (after.Format, after.Width, after.Height));
        Assert.Equal(ImageOrientation.TopLeft, after.Orientation);
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void Strip_OneKind_LeavesTheOthersAsTheyWere(string name)
    {
        byte[] source = Source(name);
        var before = ImageDecoder.ReadMetadata(source);

        foreach (var kind in new[] { MetadataKinds.Exif | MetadataKinds.Gps, MetadataKinds.Xmp, MetadataKinds.IccProfile, MetadataKinds.Iptc })
        {
            byte[] stripped = MetadataRewriter.Strip(source, kind);
            var after = ImageDecoder.ReadMetadata(stripped);

            Assert.Equal(PictureBytes(source), PictureBytes(stripped));
            if (kind.HasFlag(MetadataKinds.Exif))
                Assert.Null(after.Exif);
            else
                Assert.Equal(Describe(before.Exif), Describe(after.Exif));

            Assert.Equal(kind == MetadataKinds.Xmp ? null : Flatten(before.Xmp), Flatten(after.Xmp));
            Assert.Equal(kind == MetadataKinds.IccProfile ? null : before.IccProfile?.Data.ToArray(), after.IccProfile?.Data.ToArray());
            Assert.Equal(kind == MetadataKinds.Iptc ? null : before.Iptc?.Data.ToArray(), after.Iptc?.Data.ToArray());

            // Nothing of that kind to remove: the file is copied as it is.
            bool had = kind switch
            {
                MetadataKinds.Xmp => before.Xmp is not null,
                MetadataKinds.IccProfile => before.IccProfile is not null,
                MetadataKinds.Iptc => before.Iptc is not null,
                _ => before.Exif is not null
            };
            if (!had && name != "xmp_extended.jpg")
                Assert.Equal(Canonical.Sha256(Normalised(source)), Canonical.Sha256(stripped));
        }
    }

    [Theory]
    [InlineData("written.jpg")]
    [InlineData("written.png")]
    [InlineData("written_lossy.webp")]
    [InlineData("exif_rich_be.png")]
    public void Strip_Gps_TakesOutThePlaceAndKeepsTheRest(string name)
    {
        byte[] source = Source(name);
        var before = ImageDecoder.ReadMetadata(source);
        Assert.NotNull(before.Exif!.Gps);

        byte[] stripped = MetadataRewriter.Strip(source, MetadataKinds.Gps);
        var after = ImageDecoder.ReadMetadata(stripped);

        Assert.Null(after.Exif!.Gps);
        Assert.DoesNotContain(after.Exif, e => e.Directory == ExifDirectory.Gps);
        Assert.Equal(Describe(before.Exif).Where(e => !e.StartsWith("Gps", StringComparison.Ordinal)), Describe(after.Exif));
        Assert.Equal(before.Exif.Thumbnail.ToArray(), after.Exif.Thumbnail.ToArray());
        Assert.Equal(before.IccProfile?.Data.ToArray(), after.IccProfile?.Data.ToArray());
        Assert.Equal(before.Iptc?.Data.ToArray(), after.Iptc?.Data.ToArray());
        Assert.Equal(PictureBytes(source), PictureBytes(stripped));

        // The other half: everything but the place.
        var placeOnly = ImageDecoder.ReadMetadata(MetadataRewriter.Strip(source, MetadataKinds.Exif)).Exif!;
        Assert.All(placeOnly, e => Assert.Equal(ExifDirectory.Gps, e.Directory));
        Assert.Equal(before.Exif.Gps, placeOnly.Gps);
    }

    [Fact]
    public void Strip_Gps_FromAFileWithNoPlace_ChangesNothing()
    {
        byte[] source = MetadataRewriter.Strip(Source("written.jpg"), MetadataKinds.Gps);

        Assert.Equal(source, MetadataRewriter.Strip(source, MetadataKinds.Gps));
        Assert.Equal(Fixtures.Load(Folder, "icc_srgb.jpg"), MetadataRewriter.Strip(Fixtures.Load(Folder, "icc_srgb.jpg"), MetadataKinds.Gps));
    }

    [Fact]
    public void Strip_Gps_RemovesThePlaceFromXmp_AndDropsXmpItCannotRead()
    {
        using var picture = new PixelImage(8, 8, PixelLayout.Rgb8);
        var withPlace = new XmpBuilder()
            .Set(XmpNamespaces.Exif, "GPSLatitude", "33,51.4227S")
            .SetLocalised(XmpNamespaces.Dc, "title", "Harbour")
            .Build();
        var unreadable = XmpData.FromPacket("<x:xmpmeta GPSLatitude not closed"u8);

        byte[] stripped = MetadataRewriter.Strip(ImageEncoder.EncodePng(picture, new PngEncodeOptions { Metadata = new ImageMetadata { Xmp = withPlace } }), MetadataKinds.Gps);
        byte[] dropped = MetadataRewriter.Strip(ImageEncoder.EncodePng(picture, new PngEncodeOptions { Metadata = new ImageMetadata { Xmp = unreadable } }), MetadataKinds.Gps);

        var xmp = ImageDecoder.ReadMetadata(stripped).Xmp!;
        Assert.Equal(["dc:title"], xmp.Properties.Select(p => p.Path));
        Assert.Null(ImageDecoder.ReadMetadata(dropped).Xmp);
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void Rewrite_GivesTheFileTheMetadata_InPlaceOfItsOwn(string name)
    {
        byte[] source = Source(name);
        var format = ImageDecoder.DetectFormat(source);
        Assert.True(IccProfile.TryParse(Fixtures.Load(Folder, "p3_v4.icc"), out var profile));
        var metadata = new ImageMetadata
        {
            Exif = new ExifBuilder().SetText(0x010F, ExifDirectory.Primary, "Rewritten").SetOrientation(ImageOrientation.BottomRight).Build(),
            Xmp = new XmpBuilder().SetLocalised(XmpNamespaces.Dc, "title", "A new title").Build(),
            IccProfile = profile,
            Iptc = new IptcBuilder().Set(2, 5, "New name").Build()
        };

        using var destination = new MemoryStream();
        MetadataRewriter.Rewrite(source, metadata, destination);
        byte[] rewritten = destination.ToArray();
        var read = ImageDecoder.ReadMetadata(rewritten);

        Assert.Equal(rewritten, MetadataRewriter.Rewrite(source, metadata));
        Assert.Equal(["Primary Make", "Primary Orientation"], Describe(read.Exif).Select(e => e[..e.IndexOf('=')].Trim()));
        Assert.Equal("Rewritten", read.Exif!.Find("Make")!.Text);
        Assert.Equal(metadata.Xmp.Packet.ToArray(), read.Xmp!.Packet.ToArray());
        Assert.Equal(IccWellKnownProfile.DisplayP3, read.IccProfile!.WellKnown);
        Assert.Equal(format == ImageFormat.WebP ? null : "New name", read.Iptc?.ObjectName);
        Assert.Equal(PictureBytes(source), PictureBytes(rewritten));
        Assert.Equal(ImageOrientation.BottomRight, ImageDecoder.Identify(rewritten).Orientation);

        // Rewriting again with the same metadata settles on the same file.
        Assert.Equal(rewritten, MetadataRewriter.Rewrite(rewritten, metadata));

        // One kind changed, the rest kept: start from what the file has.
        var kept = ImageDecoder.ReadMetadata(rewritten);
        byte[] retitled = MetadataRewriter.Rewrite(rewritten, kept with { Xmp = new XmpBuilder().SetLocalised(XmpNamespaces.Dc, "title", "Again").Build() });
        var reread = ImageDecoder.ReadMetadata(retitled);
        Assert.Equal("Again", reread.Xmp!.Title);
        Assert.Equal("Rewritten", reread.Exif!.Find("Make")!.Text);
        Assert.Equal(profile.Data.ToArray(), reread.IccProfile!.Data.ToArray());

        MetadataEncodeDump(name, rewritten, new
        {
            make = "Rewritten",
            orientation = 3,
            noGps = true,
            iccSha256 = Canonical.Sha256(profile.Data.Span),
            title = "A new title",
            objectName = format == ImageFormat.WebP ? null : "New name"
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Rewrite_GivesASimpleWebPTheExtendedLayout_OnlyWhenThereIsMetadata(bool lossless, bool alpha)
    {
        using var picture = new PixelImage(9, 7, alpha ? PixelLayout.Rgba8 : PixelLayout.Rgb8);
        picture.Pixels.Span.Fill(200);
        if (alpha)
            picture.Pixels.Span[3] = 10;
        byte[] simple = ImageEncoder.EncodeWebP(picture, new WebPEncodeOptions { Lossless = lossless });
        Assert.NotEqual("VP8X"u8.ToArray(), simple[12..16]);
        var metadata = new ImageMetadata { Xmp = new XmpBuilder().Set(XmpNamespaces.Xmp, "Rating", "3").Build() };

        Assert.Equal(simple, MetadataRewriter.Strip(simple));
        Assert.Equal(simple, MetadataRewriter.Rewrite(simple, ImageMetadata.Empty));
        Assert.Equal(simple, MetadataRewriter.Rewrite(simple, new ImageMetadata { Iptc = new IptcBuilder().Set(2, 5, "x").Build() }));

        byte[] extended = MetadataRewriter.Rewrite(simple, metadata);

        Assert.Equal("VP8X"u8.ToArray(), extended[12..16]);
        Assert.Equal(alpha ? 0x14 : 0x04, extended[20]);
        Assert.Equal((9, 7), (ImageDecoder.Identify(extended).Width, ImageDecoder.Identify(extended).Height));
        Assert.Equal(3, ImageDecoder.ReadMetadata(extended).Xmp!.Rating);
        Assert.Equal(PictureBytes(simple), PictureBytes(extended));
        using var before = ImageDecoder.DecodePixels(simple);
        using var after = ImageDecoder.DecodePixels(extended);
        Assert.True(before.Pixels.Span.SequenceEqual(after.Pixels.Span));
    }

    [Fact]
    public void Jpeg_OtherImageResources_StayWhenIptcGoesOrChanges()
    {
        byte[] source = Fixtures.Load(Folder, "iptc.jpg");
        Assert.Equal([0x03ED, 0x0BB8, 0x0404, 0x0425], ResourceIds(source));

        // The datasets go, and with them the digest that vouched for them; the rest stay.
        Assert.Equal([0x03ED, 0x0BB8], ResourceIds(MetadataRewriter.Strip(source, MetadataKinds.Iptc)));
        Assert.Equal([0x03ED, 0x0BB8], ResourceIds(MetadataRewriter.Strip(source)));

        byte[] renamed = MetadataRewriter.Rewrite(source, new ImageMetadata { Iptc = new IptcBuilder().Set(2, 5, "Renamed").Build() });
        Assert.Equal([0x03ED, 0x0BB8, 0x0404], ResourceIds(renamed));
        Assert.Equal("Renamed", ImageDecoder.ReadMetadata(renamed).Iptc!.ObjectName);

        // Not asked to touch IPTC: the segment is copied as it is.
        Assert.Equal([0x03ED, 0x0BB8, 0x0404, 0x0425], ResourceIds(MetadataRewriter.Strip(source, MetadataKinds.Xmp)));
    }

    [Fact]
    public void Jpeg_ExtendedXmp_GoesWithItsPacket_AndIsOtherwiseCopiedAsItIs()
    {
        byte[] source = Fixtures.Load(Folder, "xmp_extended.jpg");

        byte[] withoutXmp = MetadataRewriter.Strip(source, MetadataKinds.Xmp);
        Assert.True(withoutXmp.AsSpan().IndexOf("http://ns.adobe.com/xmp/extension/"u8) < 0);
        Assert.True(withoutXmp.AsSpan().IndexOf("http://ns.adobe.com/xap/1.0/"u8) < 0);

        Assert.Equal(source, MetadataRewriter.Strip(source, MetadataKinds.Iptc | MetadataKinds.IccProfile));
    }

    [Theory]
    [InlineData("orientation", "orientation6.tif")]
    [InlineData("metadata", "xmp.gif")]
    [InlineData("metadata", "heic_basic.heic")]
    [InlineData("metadata", "avif_pillow.avif")]
    [InlineData("metadata", "srgb_v4.icc")]
    public void OtherFormats_AreUnsupported(string folder, string file)
    {
        byte[] source = Fixtures.Load(folder, file);

        Assert.Equal(ImagingErrorKind.Unsupported, Assert.Throws<ImagingException>(() => MetadataRewriter.Strip(source)).Kind);
        Assert.Equal(ImagingErrorKind.Unsupported, Assert.Throws<ImagingException>(() => MetadataRewriter.Rewrite(source, ImageMetadata.Empty)).Kind);
    }

    [Fact]
    public void DamagedContainers_AreCorrupt_AndArgumentsAreChecked()
    {
        byte[] jpeg = Source("written.jpg");
        byte[] png = Source("written.png");

        Assert.Equal(ImagingErrorKind.Corrupt, Assert.Throws<ImagingException>(() => MetadataRewriter.Strip(jpeg[..40])).Kind);
        Assert.Equal(ImagingErrorKind.Corrupt, Assert.Throws<ImagingException>(() => MetadataRewriter.Strip(png[..30])).Kind);

        var noHeader = (byte[])png.Clone();
        "IHDR"u8.CopyTo(noHeader.AsSpan(12));
        noHeader[12] = (byte)'x';
        Assert.Equal(ImagingErrorKind.Corrupt, Assert.Throws<ImagingException>(() => MetadataRewriter.Strip(noHeader)).Kind);

        Assert.Throws<ArgumentNullException>(() => MetadataRewriter.Rewrite(jpeg, null!));
        Assert.Throws<ArgumentNullException>(() => MetadataRewriter.Rewrite(jpeg, ImageMetadata.Empty, null!));
        Assert.Throws<ArgumentNullException>(() => MetadataRewriter.Strip(jpeg, (Stream)null!));
    }

    // ---- helpers ----

    /// <summary>A fixture, or for the "written" names a file this library encodes with every kind of metadata.</summary>
    private static byte[] Source(string name)
    {
        if (!name.StartsWith("written", StringComparison.Ordinal))
            return Fixtures.Load(Folder, name);

        Assert.True(IccProfile.TryParse(Fixtures.Load(Folder, "srgb_v4.icc"), out var profile));
        var metadata = new ImageMetadata
        {
            Exif = ImageDecoder.ReadMetadata(Fixtures.Load(Folder, "exif_rich_le.jpg")).Exif,
            Xmp = XmpData.FromPacket(Fixtures.Load(Folder, "xmp_canonical.xmp")),
            IccProfile = profile,
            Iptc = IptcData.Read(Fixtures.Load(Folder, "iptc_utf8.iim"))
        };

        bool alpha = name.Contains("alpha", StringComparison.Ordinal);
        using var picture = new PixelImage(12, 10, alpha ? PixelLayout.Rgba8 : PixelLayout.Rgb8);
        var pixels = picture.Pixels.Span;
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)(i * 37 + (i >> 3));

        return name switch
        {
            "written.jpg" => ImageEncoder.EncodeJpeg(picture, new JpegEncodeOptions { Metadata = metadata }),
            "written.png" => ImageEncoder.EncodePng(picture, new PngEncodeOptions { Metadata = metadata }),
            "written_lossless.webp" => ImageEncoder.EncodeWebP(picture, new WebPEncodeOptions { Lossless = true, Metadata = metadata }),
            _ => ImageEncoder.EncodeWebP(picture, new WebPEncodeOptions { Metadata = metadata })
        };
    }

    /// <summary>
    /// The bytes that are the picture: a JPEG from its first scan to its end; a PNG's IHDR and
    /// IDAT chunks, whole; a WebP's ALPH, VP8 and VP8L chunk payloads.
    /// </summary>
    private static byte[] PictureBytes(byte[] file)
    {
        using var picture = new MemoryStream();
        switch (ImageDecoder.DetectFormat(file))
        {
            case ImageFormat.Jpeg:
                // Markers cannot occur inside a segment's payload by accident of this search:
                // walk the segments to the scan.
                int at = 2;
                while (file[at + 1] != 0xDA)
                    at += 2 + BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(at + 2));
                picture.Write(file.AsSpan(at));
                break;

            case ImageFormat.Png:
                for (int pos = 8; pos < file.Length;)
                {
                    int length = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(pos));
                    var type = file.AsSpan(pos + 4, 4);
                    if (type.SequenceEqual("IHDR"u8) || type.SequenceEqual("IDAT"u8) || type.SequenceEqual("PLTE"u8) || type.SequenceEqual("tRNS"u8))
                        picture.Write(file.AsSpan(pos, length + 12));
                    pos += length + 12;
                }

                break;

            default:
                for (int pos = 12; pos + 8 <= file.Length;)
                {
                    int length = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(pos + 4));
                    var tag = file.AsSpan(pos, 4);
                    if (tag.SequenceEqual("VP8 "u8) || tag.SequenceEqual("VP8L"u8) || tag.SequenceEqual("ALPH"u8))
                        picture.Write(file.AsSpan(pos, 8 + length));
                    pos += 8 + length + (length & 1);
                }

                break;
        }

        Assert.True(picture.Length > 0);
        return picture.ToArray();
    }

    /// <summary>
    /// The file as a copy by the rewriter leaves it when nothing changes: a WebP loses any bytes
    /// after its RIFF data, and nothing else differs.
    /// </summary>
    private static byte[] Normalised(byte[] file) =>
        ImageDecoder.DetectFormat(file) == ImageFormat.WebP ? file[..(8 + BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(4)))] : file;

    /// <summary>
    /// Every entry and a hash of its value, but for where the thumbnail is: that is an offset
    /// into the block, which rightly changes when the block is laid out again.
    /// </summary>
    private static List<string> Describe(ExifData? exif) => exif is null
        ? []
        : exif.Where(e => !(e.Directory == ExifDirectory.Thumbnail && e.Tag == 0x0201))
            .Select(e => $"{e.Directory} {e.Name} = {Canonical.Sha256(e.Bytes.Span)}").ToList();

    private static List<string>? Flatten(XmpData? xmp)
    {
        if (xmp is null)
            return null;

        var nodes = new List<string>();
        foreach (var property in xmp.Properties)
            Add(property);
        return nodes;

        void Add(XmpProperty property)
        {
            nodes.Add($"{property.Path} = {property.Value}");
            foreach (var qualifier in property.Qualifiers)
                nodes.Add($"{qualifier.Path} = {qualifier.Value}");
            foreach (var child in property.Children)
                Add(child);
        }
    }

    /// <summary>The identifiers of the image resources in a JPEG's APP13 segment.</summary>
    private static List<int> ResourceIds(byte[] jpeg)
    {
        var ids = new List<int>();
        int at = jpeg.AsSpan().IndexOf("Photoshop 3.0\0"u8);
        if (at < 0)
            return ids;

        int segmentLength = BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at - 2));
        var resources = new PhotoshopResources(jpeg.AsSpan(at + 14, segmentLength - 2 - 14));
        while (resources.MoveNext())
            ids.Add(resources.Id);
        return ids;
    }

    private static void MetadataEncodeDump(string name, byte[] data, object described)
    {
        if (Environment.GetEnvironmentVariable("TFM_IMAGING_METADATA_DUMP") is not { Length: > 0 } folder)
            return;

        Directory.CreateDirectory(folder);
        string file = "rewritten_" + name;
        File.WriteAllBytes(Path.Combine(folder, file), data);
        var options = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
        File.WriteAllText(Path.Combine(folder, file + ".json"), JsonSerializer.Serialize(described, options));
    }
}
