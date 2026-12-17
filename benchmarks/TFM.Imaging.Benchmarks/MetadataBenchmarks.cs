using BenchmarkDotNet.Attributes;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Xmp;

namespace TFM.Imaging.Benchmarks;

/// <summary>
/// Reading a photograph's metadata, against MetadataExtractor 2.9.3, the library a media
/// catalogue would otherwise use for it. The input is a corpus photograph given what a camera
/// and an editor leave in one: an EXIF block with a GPS directory, a maker note and a thumbnail,
/// an XMP packet, an ICC profile and IPTC datasets.
/// </summary>
/// <remarks>
/// The rows pair up. <c>Read</c> is each library's call that finds and parses the metadata;
/// MetadataExtractor parses everything then, TFM.Imaging leaves XMP unparsed until a property is
/// asked for. <c>ReadAndDescribe</c> is the catalogue's whole job, every value as text for an
/// index, so both sides have then parsed and formatted everything. <c>Position</c> is the
/// commonest single question. The last two rows have no counterpart: MetadataExtractor does not
/// write.
/// </remarks>
[MemoryDiagnoser]
public class MetadataBenchmarks
{
    private byte[] _data = [];

    [Params("M/real_lake.jpg", "M/real_lake.png", "M/photo_lossy_q80.webp")]
    public string File { get; set; } = string.Empty;

    [GlobalSetup]
    public void Setup()
    {
        byte[] plain = Corpus.Load(File);
        _data = MetadataRewriter.Rewrite(plain, PhotographMetadata(plain));

        // Both libraries must find the same things in it, or the rows compare different work.
        var mine = ImageDecoder.ReadMetadata(_data);
        var theirs = ImageMetadataReader.ReadMetadata(new MemoryStream(_data));
        var theirPlace = theirs.OfType<GpsDirectory>().FirstOrDefault()?.GetGeoLocation();
        bool theirXmp = theirs.OfType<XmpDirectory>().Any(d => d.XmpMeta is not null);
        if (mine.Exif?.Gps is null || mine.Xmp is null || mine.IccProfile is null || theirPlace is null || !theirXmp ||
            Math.Abs(theirPlace.Value.Latitude - mine.Exif.Gps.Latitude) > 1e-6)
        {
            throw new InvalidOperationException($"The two libraries do not read the same metadata from {File}.");
        }
    }

    [Benchmark(Baseline = true)]
    public int MetadataExtractor_Read() => ImageMetadataReader.ReadMetadata(new MemoryStream(_data)).Count;

    [Benchmark]
    public int TfmImaging_Read()
    {
        var metadata = ImageDecoder.ReadMetadata(_data);
        return metadata.Exif!.Count;
    }

    [Benchmark]
    public int MetadataExtractor_ReadAndDescribe()
    {
        int length = 0;
        foreach (var directory in ImageMetadataReader.ReadMetadata(new MemoryStream(_data)))
        {
            foreach (var tag in directory.Tags)
                length += tag.Description?.Length ?? 0;
            if (directory is XmpDirectory { XmpMeta: { } xmp })
            {
                foreach (var property in xmp.Properties)
                    length += property.Value?.Length ?? 0;
            }
        }

        return length;
    }

    [Benchmark]
    public int TfmImaging_ReadAndDescribe()
    {
        var metadata = ImageDecoder.ReadMetadata(_data);
        int length = 0;
        foreach (var entry in metadata.Exif!)
            length += entry.Description.Length;
        foreach (var property in metadata.Xmp!.Properties)
            length += Length(property);
        length += metadata.IccProfile!.Description?.Length ?? 0;
        if (metadata.Iptc is { } iptc)
        {
            foreach (var entry in iptc)
                length += entry.Text.Length;
        }

        return length;

        static int Length(XmpProperty property)
        {
            int total = property.Value?.Length ?? 0;
            foreach (var child in property.Children)
                total += Length(child);
            return total;
        }
    }

    [Benchmark]
    public double MetadataExtractor_Position() =>
        ImageMetadataReader.ReadMetadata(new MemoryStream(_data)).OfType<GpsDirectory>().First().GetGeoLocation()!.Value.Latitude;

    [Benchmark]
    public double TfmImaging_Position() =>
        ImageDecoder.ReadMetadata(_data, new MetadataReadOptions { Kinds = MetadataKinds.Gps }).Exif!.Gps!.Latitude;

    [Benchmark]
    public int TfmImaging_Strip() => MetadataRewriter.Strip(_data).Length;

    [Benchmark]
    public int TfmImaging_StripPosition() => MetadataRewriter.Strip(_data, MetadataKinds.Gps).Length;

    /// <summary>What a camera and an editor leave in a photograph, built with the library's own builders.</summary>
    private static ImageMetadata PhotographMetadata(byte[] photograph)
    {
        var thumbnail = ImageRenderer.Render(photograph, new RenderOptions { Resize = new ResizeOptions { Width = 160, Height = 120 }, Quality = 75 });
        var taken = new DateTimeOffset(2024, 3, 9, 17, 45, 30, 250, TimeSpan.FromHours(10));

        var exif = new ExifBuilder()
            .SetText(0x010F, ExifDirectory.Primary, "Acme")
            .SetText(0x0110, ExifDirectory.Primary, "TestCam 1000")
            .SetOrientation(ImageOrientation.TopLeft)
            .SetRational(0x011A, ExifDirectory.Primary, new Rational(72, 1))
            .SetRational(0x011B, ExifDirectory.Primary, new Rational(72, 1))
            .SetShort(0x0128, ExifDirectory.Primary, 2)
            .SetText(0x0131, ExifDirectory.Primary, "Camera firmware 1.2.3")
            .SetText(0x0132, ExifDirectory.Primary, "2024:03:09 17:45:30")
            .SetText(0x013B, ExifDirectory.Primary, "Ada Example")
            .SetText(0x8298, ExifDirectory.Primary, "Copyright 2024 Example")
            .SetRational(0x829A, ExifDirectory.Exif, new Rational(1, 250))
            .SetRational(0x829D, ExifDirectory.Exif, new Rational(28, 10))
            .SetShort(0x8822, ExifDirectory.Exif, 3)
            .SetShort(0x8827, ExifDirectory.Exif, 200)
            .SetBytes(0x9000, ExifDirectory.Exif, "0232"u8)
            .SetText(0x9004, ExifDirectory.Exif, "2024:03:09 17:45:30")
            .SetBytes(0x9101, ExifDirectory.Exif, [1, 2, 3, 0])
            .SetSignedRational(0x9201, ExifDirectory.Exif, new Rational(7965784, 1000000))
            .SetRational(0x9202, ExifDirectory.Exif, new Rational(2970854, 1000000))
            .SetSignedRational(0x9204, ExifDirectory.Exif, new Rational(-1, 3))
            .SetShort(0x9207, ExifDirectory.Exif, 5)
            .SetShort(0x9208, ExifDirectory.Exif, 1)
            .SetShort(0x9209, ExifDirectory.Exif, 0x19)
            .SetRational(0x920A, ExifDirectory.Exif, new Rational(35, 1))
            .SetBytes(0x927C, ExifDirectory.Exif, new byte[8192])
            .SetBytes(0x9286, ExifDirectory.Exif, "ASCII\0\0\0Evening light over the water"u8)
            .SetBytes(0xA000, ExifDirectory.Exif, "0100"u8)
            .SetShort(0xA001, ExifDirectory.Exif, 1)
            .SetLong(0xA002, ExifDirectory.Exif, 1024)
            .SetLong(0xA003, ExifDirectory.Exif, 768)
            .SetShort(0xA402, ExifDirectory.Exif, 0)
            .SetShort(0xA403, ExifDirectory.Exif, 0)
            .SetShort(0xA405, ExifDirectory.Exif, 52)
            .SetShort(0xA406, ExifDirectory.Exif, 1)
            .SetRational(0xA432, ExifDirectory.Exif, new Rational(24, 1), new Rational(70, 1), new Rational(28, 10), new Rational(28, 10))
            .SetText(0xA434, ExifDirectory.Exif, "Acme 24-70mm F2.8")
            .SetText(0x0001, ExifDirectory.Interop, "R98")
            .SetDateTimeOriginal(taken)
            .SetGpsPosition(-33.857044, 151.215, altitude: 12.5)
            .SetThumbnail(thumbnail.Bytes)
            .Build();

        var xmp = new XmpBuilder()
            .SetLocalised(XmpNamespaces.Dc, "title", "Harbour at dusk")
            .SetLocalised(XmpNamespaces.Dc, "title", "Hafen bei D\u00E4mmerung", "de")
            .SetLocalised(XmpNamespaces.Dc, "description", "Boats at their moorings, late in the day, the lights along the quay just coming on.")
            .SetLocalised(XmpNamespaces.Dc, "rights", "Copyright 2024 Example")
            .SetItems(XmpNamespaces.Dc, "creator", ["Ada Example"], XmpValueKind.Seq)
            .SetItems(XmpNamespaces.Dc, "subject", ["harbour", "dusk", "boats", "water", "evening", "quay", "lights", "moorings"])
            .Set(XmpNamespaces.Dc, "format", "image/jpeg")
            .SetDate(XmpNamespaces.Xmp, "CreateDate", taken)
            .SetDate(XmpNamespaces.Xmp, "ModifyDate", taken.AddDays(1))
            .SetDate(XmpNamespaces.Xmp, "MetadataDate", taken.AddDays(1))
            .Set(XmpNamespaces.Xmp, "CreatorTool", "Example Photo Editor 12.1")
            .Set(XmpNamespaces.Xmp, "Rating", "4")
            .Set(XmpNamespaces.Xmp, "Label", "Select")
            .Set(XmpNamespaces.XmpRights, "Marked", "True")
            .Set(XmpNamespaces.XmpMM, "DocumentID", "xmp.did:0f2a4c6e-1111-4222-8333-444455556666")
            .Set(XmpNamespaces.XmpMM, "InstanceID", "xmp.iid:7b8c9d0e-aaaa-4bbb-8ccc-ddddeeeeffff")
            .Set(XmpNamespaces.Photoshop, "City", "Sydney")
            .Set(XmpNamespaces.Photoshop, "Country", "Australia")
            .Set(XmpNamespaces.Photoshop, "Headline", "Evening on the water")
            .Set(XmpNamespaces.Photoshop, "Credit", "Example Pictures")
            .Set(XmpNamespaces.Tiff, "Make", "Acme")
            .Set(XmpNamespaces.Tiff, "Model", "TestCam 1000")
            .Set(XmpNamespaces.Exif, "FNumber", "28/10")
            .Set(XmpNamespaces.Exif, "ExposureTime", "1/250")
            .SetStruct(XmpNamespaces.Exif, "Flash", (XmpNamespaces.Exif, "Fired", "True"), (XmpNamespaces.Exif, "Mode", "2"), (XmpNamespaces.Exif, "Return", "0"))
            .Build();

        var iptc = new IptcBuilder()
            .Set(2, 5, "Harbour")
            .Set(2, 105, "Evening on the water")
            .Set(2, 120, "Boats at their moorings, late in the day, the lights along the quay just coming on.")
            .SetKeywords(["harbour", "dusk", "boats", "water", "evening"])
            .Set(2, 80, "Ada Example")
            .Set(2, 90, "Sydney")
            .Set(2, 101, "Australia")
            .Set(2, 110, "Example Pictures")
            .Set(2, 116, "Copyright 2024 Example")
            .Set(2, 55, "20240309")
            .Build();

        // The profile is the test fixtures' sRGB: a real file would carry one of a few kilobytes too.
        string profilePath = Path.Combine(Corpus.Root, "..", "..", "..", "tests", "fixtures", "metadata", "srgb_v4.icc");
        if (!IccProfile.TryParse(System.IO.File.ReadAllBytes(profilePath), out var profile))
            throw new InvalidOperationException($"{profilePath} is not an ICC profile.");

        return new ImageMetadata { Exif = exif, Xmp = xmp, IccProfile = profile, Iptc = iptc };
    }
}
