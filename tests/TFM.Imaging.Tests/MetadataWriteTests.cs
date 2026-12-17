using System.Text;

namespace TFM.Imaging.Tests;

/// <summary>
/// The metadata writers: what is built or read must come back the same after being written and
/// read again, and what the builders refuse must be refused. Whole files written with metadata
/// are checked against other software by tests/fixtures/verify_metadata.py.
/// </summary>
public class MetadataWriteTests
{
    private const string Folder = "metadata";
    private const string TestNamespace = "http://example.com/ns/test/1.0/";

    // ---- EXIF ----

    [Theory]
    [InlineData("exif_rich_le.jpg")]
    [InlineData("exif_rich_be.jpg")]
    public void Exif_WrittenAndReadAgain_IsTheSame(string file)
    {
        var original = ImageDecoder.ReadMetadata(Fixtures.Load(Folder, file)).Exif!;

        var block = original.ToBlock();
        var again = ExifReader.Read(block)!;

        Assert.Equal(file.Contains("_be") ? "MM"u8.ToArray() : "II"u8.ToArray(), block[..2]);
        AssertSameEntries(original, again);
        Assert.Equal(original.Thumbnail.ToArray(), again.Thumbnail.ToArray());
        Assert.Equal(original.Gps, again.Gps);
        Assert.Equal(original.DateTimeOriginal, again.DateTimeOriginal);
        Assert.Equal(original.ColourSpace, again.ColourSpace);

        // Writing what was read again changes nothing more: the layout is settled.
        Assert.Equal(block, again.ToBlock());
    }

    [Fact]
    public void MakerNote_StaysAtItsOffset_UnlessWhatPrecedesItGrows()
    {
        var original = ImageDecoder.ReadMetadata(Fixtures.Load(Folder, "exif_rich_le.png")).Exif!;
        var note = original.Find("MakerNote")!.Bytes.ToArray();
        int was = OffsetOf(ExifBlockOf("exif_rich_le.png"), note);

        Assert.Equal(was, OffsetOf(original.ToBlock(), note));

        // Take out values that sat before it: padding brings it back.
        var smaller = ExifBuilder.From(original)
            .Remove(0x829A, ExifDirectory.Exif).Remove(0x829D, ExifDirectory.Exif).Remove(0x010F, ExifDirectory.Primary)
            .Build();
        Assert.Equal(was, OffsetOf(smaller.ToBlock(), note));
        Assert.Null(ExifReader.Read(smaller.ToBlock())!.Find("FNumber"));

        // Put a long value before it: it has to move, and is still read whole.
        var larger = ExifBuilder.From(original).SetText(0x010E, ExifDirectory.Primary, new string('d', 500)).Build();
        var moved = larger.ToBlock();
        Assert.NotEqual(was, OffsetOf(moved, note));
        Assert.Equal(note, ExifReader.Read(moved)!.Find("MakerNote")!.Bytes.ToArray());
    }

    [Fact]
    public void ExifBuilder_FromNothing_WritesWhatWasSet()
    {
        var taken = new DateTimeOffset(2024, 3, 9, 17, 45, 30, 250, TimeSpan.FromHours(10));
        var thumbnail = ImageDecoder.ReadMetadata(Fixtures.Load(Folder, "exif_rich_le.jpg")).Exif!.Thumbnail;

        var built = new ExifBuilder()
            .SetText(0x010F, ExifDirectory.Primary, "Acme")
            .SetText(0x013B, ExifDirectory.Primary, "Zo\u00EB")
            .SetOrientation(ImageOrientation.RightTop)
            .SetRational(0x829D, ExifDirectory.Exif, new Rational(28, 10))
            .SetSignedRational(0x9204, ExifDirectory.Exif, new Rational(-1, 3))
            .SetShort(0x8827, ExifDirectory.Exif, 200, 400)
            .SetLong(0xA002, ExifDirectory.Exif, 4032)
            .SetBytes(0x9000, ExifDirectory.Exif, "0232"u8)
            .SetBytes(0x9286, ExifDirectory.Exif, "ASCII\0\0\0A comment"u8)
            .SetText(0x0001, ExifDirectory.Interop, "R98")
            .SetDateTimeOriginal(taken)
            .SetGpsPosition(-33.857044, 151.215000, altitude: -58.7)
            .SetThumbnail(thumbnail.Span)
            .Build();

        // The built metadata answers before it is ever written, and the same after.
        foreach (var exif in new[] { built, ExifReader.Read(built.ToBlock())! })
        {
            Assert.Equal("Acme", exif.Find("Make")!.Text);
            Assert.Equal("Zo\u00EB", exif.Find("Artist")!.Text);
            Assert.Equal(ImageOrientation.RightTop, exif.Orientation);
            Assert.Equal("f/2.8", exif.Find("FNumber")!.Description);
            Assert.Equal(new Rational(-1, 3), exif.Find("ExposureBiasValue")!.Rationals[0]);
            Assert.Equal([200, 400], exif.Find("ISOSpeedRatings")!.Numbers);
            Assert.Equal(4032, exif.Find("PixelXDimension")!.Numbers[0]);
            Assert.Equal("2.32", exif.Find("ExifVersion")!.Description);
            Assert.Equal("A comment", exif.Find("UserComment")!.Description);
            Assert.Equal("R98", exif.Find(0x0001, ExifDirectory.Interop)!.Text);
            Assert.Equal(taken, exif.DateTimeOriginal);
            Assert.Equal(taken.Offset, exif.DateTimeOriginal!.Value.Offset);
            Assert.Equal(-33.857044, exif.Gps!.Latitude, 6);
            Assert.Equal(151.215, exif.Gps.Longitude, 6);
            Assert.Equal(-58.7, exif.Gps.Altitude!.Value, 3);
            Assert.Equal(thumbnail.ToArray(), exif.Thumbnail.ToArray());
            Assert.Equal(6, exif.Find(0x0103, ExifDirectory.Thumbnail)!.Numbers[0]);
        }

        Dump("built.exif", built.ToBlock());
    }

    [Fact]
    public void ExifBuilder_EmptyOrThumbnailOnly_StillWritesAReadableBlock()
    {
        var empty = new ExifBuilder().Build();
        Assert.Empty(empty);
        Assert.Null(ExifReader.Read(empty.ToBlock()));
        Assert.Equal(14, empty.ToBlock().Length);

        // A directory removed takes its pointer with it; removing the thumbnail takes its directory.
        var original = ImageDecoder.ReadMetadata(Fixtures.Load(Folder, "exif_rich_be.webp")).Exif!;
        var stripped = ExifReader.Read(ExifBuilder.From(original)
            .RemoveDirectory(ExifDirectory.Gps).RemoveDirectory(ExifDirectory.Thumbnail).RemoveDirectory(ExifDirectory.Interop)
            .Build().ToBlock())!;

        Assert.Null(stripped.Gps);
        Assert.True(stripped.Thumbnail.IsEmpty);
        Assert.DoesNotContain(stripped, e => e.Directory is ExifDirectory.Gps or ExifDirectory.Thumbnail or ExifDirectory.Interop);
        Assert.Equal("Acme", stripped.Find("Make")!.Text);
        Assert.Equal(ExifColourSpace.Uncalibrated, stripped.ColourSpace);
    }

    [Fact]
    public void EntryCopiedFromABlockOfTheOtherByteOrder_KeepsItsNumbers()
    {
        var bigEndian = ImageDecoder.ReadMetadata(Fixtures.Load(Folder, "exif_rich_be.jpg")).Exif!;

        var builder = new ExifBuilder();
        foreach (string name in new[] { "FNumber", "ISOSpeedRatings", "PixelXDimension", "ExposureBiasValue", "Make", "MakerNote" })
            builder.Set(bigEndian.Find(name)!);
        var littleEndian = ExifReader.Read(builder.Build().ToBlock())!;

        Assert.False(littleEndian[0].IsBigEndian);
        foreach (var entry in littleEndian)
        {
            var source = bigEndian.Find(entry.Name)!;
            Assert.Equal(source.Numbers, entry.Numbers);
            Assert.Equal(source.Rationals, entry.Rationals);
            Assert.Equal(source.Text, entry.Text);
        }

        Assert.Equal(bigEndian.Find("MakerNote")!.Bytes.ToArray(), littleEndian.Find("MakerNote")!.Bytes.ToArray());
    }

    [Fact]
    public void UnnamedEntries_SurviveARewrite()
    {
        // A directory with Make and with tag 0xC4A5, which this library has no name for.
        var block = new byte[60];
        "II"u8.CopyTo(block);
        block[2] = 42;
        block[4] = 8;
        block[8] = 2;
        WriteEntry(block, 10, 0x010F, type: 2, count: 4, "Acm\0"u8);
        WriteEntry(block, 22, 0xC4A5, type: 7, count: 4, [9, 8, 7, 6]);

        var read = ExifReader.Read(block)!;
        Assert.Single(read);
        Assert.Single(read.Unnamed);

        var again = ExifReader.Read(ExifBuilder.From(read).SetOrientation(ImageOrientation.BottomRight).Build().ToBlock())!;

        Assert.Equal(2, again.Count);
        Assert.Equal([9, 8, 7, 6], again.Unnamed.Single(e => e.Tag == 0xC4A5).WritableBytes);
    }

    [Fact]
    public void TiffFileMetadata_WrittenAsABlock_LeavesTheImageStructureBehind()
    {
        var tiff = ImageDecoder.ReadMetadata(Fixtures.Load("orientation", "orientation6.tif")).Exif!;
        Assert.NotNull(tiff.Find("StripOffsets"));

        var block = ExifReader.Read(tiff.ToBlock())!;

        Assert.Equal(ImageOrientation.RightTop, block.Orientation);
        Assert.Null(block.Find("StripOffsets"));
        Assert.Null(block.Find("ImageWidth"));
        Assert.Null(block.Find("Compression"));
    }

    [Fact]
    public void ExifBuilder_RefusesWhatABlockCannotHold()
    {
        var builder = new ExifBuilder();

        Assert.Throws<ArgumentException>(() => builder.SetText(0x010F, ExifDirectory.Primary, "\u65E5\u672C"));
        Assert.Throws<ArgumentException>(() => builder.SetText(0x010F, ExifDirectory.Primary, "a\0b"));
        Assert.Throws<ArgumentException>(() => builder.SetLong(0x8769, ExifDirectory.Primary, 8));
        Assert.Throws<ArgumentException>(() => builder.SetLong(0x8825, ExifDirectory.Exif, 8));
        Assert.Throws<ArgumentException>(() => builder.SetLong(0x0201, ExifDirectory.Thumbnail, 8));
        Assert.Throws<ArgumentException>(() => builder.SetShort(0x0112, ExifDirectory.Primary));
        Assert.Throws<ArgumentException>(() => builder.SetBytes(0x9000, ExifDirectory.Exif, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.SetBytes(0x9000, ExifDirectory.Exif, [1], TiffFieldType.Long));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.SetRational(0x829D, ExifDirectory.Exif, new Rational(-1, 2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.SetSignedRational(0x9204, ExifDirectory.Exif, new Rational(long.MaxValue, 2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.SetOrientation((ImageOrientation)9));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.SetGpsPosition(91, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.SetGpsPosition(0, double.NaN));
        Assert.Throws<ArgumentException>(() => builder.SetThumbnail([1, 2, 3, 4]));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.SetText(0x010F, (ExifDirectory)99, "x"));
        Assert.Empty(builder.Build());

        // The interchange format tag is a pointer only in the thumbnail's directory.
        builder.SetLong(0x0201, ExifDirectory.Primary, 8);
        Assert.Single(builder.Build());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-89.99999999, 179.99999999)]
    [InlineData(51.5074, -0.1277)]
    [InlineData(-0.0000001, 0.0000001)]
    public void GpsPosition_RoundTripsToWithinItsPrecision(double latitude, double longitude)
    {
        var gps = ExifReader.Read(new ExifBuilder().SetGpsPosition(latitude, longitude).Build().ToBlock())!.Gps!;

        Assert.Equal(latitude, gps.Latitude, 7);
        Assert.Equal(longitude, gps.Longitude, 7);
        Assert.Null(gps.Altitude);
    }

    // ---- XMP ----

    [Theory]
    [InlineData("xmp_canonical.xmp")]
    [InlineData("xmp_compact.xmp")]
    [InlineData("xmp_utf16.xmp")]
    public void Xmp_RebuiltFromAPacket_HasTheSameProperties(string file)
    {
        var original = XmpData.FromPacket(Fixtures.Load(Folder, file));

        var rebuilt = XmpBuilder.From(original).Build();

        Assert.True(rebuilt.IsReadable);
        Assert.Equal(Flatten(original), Flatten(rebuilt));
        Assert.StartsWith("<?xpacket begin=", Encoding.UTF8.GetString(rebuilt.Packet.Span));
        Assert.EndsWith("<?xpacket end=\"w\"?>", Encoding.UTF8.GetString(rebuilt.Packet.Span));

        // Rebuilding what was built gives the same bytes.
        Assert.Equal(rebuilt.Packet.ToArray(), XmpBuilder.From(rebuilt).Build().Packet.ToArray());
        Dump(Path.ChangeExtension(file, ".rebuilt.xmp"), rebuilt.Packet.ToArray());
    }

    [Fact]
    public void XmpBuilder_FromNothing_WritesWhatWasSet()
    {
        var created = new DateTimeOffset(2024, 3, 9, 17, 45, 30, 250, TimeSpan.FromHours(-5.5));

        var xmp = new XmpBuilder()
            .SetLocalised(XmpNamespaces.Dc, "title", "Hafen", "de")
            .SetLocalised(XmpNamespaces.Dc, "title", "Harbour <at> dusk & \"more\"")
            .SetLocalised(XmpNamespaces.Dc, "title", "Hafen bei D\u00E4mmerung \U0001F305", "de")
            .SetItems(XmpNamespaces.Dc, "subject", ["harbour", "", "a\r\nb\tc"])
            .SetItems(XmpNamespaces.Dc, "creator", ["Ada", "Bob"], XmpValueKind.Seq)
            .Set(XmpNamespaces.Xmp, "Rating", "5")
            .Set(XmpNamespaces.Xmp, "Rating", "4")
            .SetDate(XmpNamespaces.Xmp, "CreateDate", created)
            .SetStruct(XmpNamespaces.Exif, "Flash", (XmpNamespaces.Exif, "Fired", "True"), (XmpNamespaces.Exif, "Mode", "2"))
            .RegisterPrefix(TestNamespace, "test")
            .Set(TestNamespace, "Odd", "control\u0001char and lone \uD800 surrogate")
            .Set("http://example.com/ns/unregistered/", "Thing", "x")
            .Set(XmpNamespaces.Xmp, "CreatorTool", "to be removed")
            .Remove(XmpNamespaces.Xmp, "CreatorTool")
            .Build();

        Assert.True(xmp.IsReadable);
        Assert.Equal("Harbour <at> dusk & \"more\"", xmp.Title);
        Assert.Equal("Hafen bei D\u00E4mmerung \U0001F305", xmp.GetLocalisedText(XmpNamespaces.Dc, "title", "de"));
        Assert.Equal(["x-default", "de"], xmp.Find(XmpNamespaces.Dc, "title")!.Children.Select(c => c.Language));
        Assert.Equal(["harbour", "", "a\r\nb\tc"], xmp.Keywords);
        Assert.Equal(XmpValueKind.Seq, xmp.Find(XmpNamespaces.Dc, "creator")!.Kind);
        Assert.Equal(4, xmp.Rating);
        Assert.Equal(created, xmp.CreateDate);
        Assert.Equal(created.Offset, xmp.CreateDate!.Value.Offset);
        Assert.Equal(["exif:Flash/exif:Fired", "exif:Flash/exif:Mode"], xmp.Find(XmpNamespaces.Exif, "Flash")!.Children.Select(c => c.Path));
        Assert.Equal("controlchar and lone  surrogate", xmp.GetText(TestNamespace, "Odd"));
        Assert.Equal("test:Odd", xmp.Find(TestNamespace, "Odd")!.Path);
        Assert.Equal("ns1:Thing", xmp.Find("http://example.com/ns/unregistered/", "Thing")!.Path);
        Assert.Null(xmp.CreatorTool);
        Dump("built.xmp", xmp.Packet.ToArray());
    }

    [Fact]
    public void XmpBuilder_Empty_WritesAPacketWithNoProperties()
    {
        var xmp = new XmpBuilder().Build();

        Assert.True(xmp.IsReadable);
        Assert.Empty(xmp.Properties);
    }

    [Fact]
    public void XmpBuilder_CopiesAPropertyWithEverythingItHolds()
    {
        var source = XmpData.FromPacket(Fixtures.Load(Folder, "xmp_canonical.xmp"));

        var xmp = new XmpBuilder()
            .Set(source.Find(TestNamespace, "Note")!)
            .Set(source.Find(TestNamespace, "Nested")!)
            .Build();

        Assert.Equal(
            Flatten(source).Where(n => n.Path.StartsWith("test:Nested", StringComparison.Ordinal) || n.Path.StartsWith("test:Note", StringComparison.Ordinal)),
            Flatten(xmp));
    }

    [Fact]
    public void XmpBuilder_RefusesWhatAPacketCannotHold()
    {
        var builder = new XmpBuilder();

        Assert.Throws<ArgumentException>(() => builder.Set(XmpNamespaces.Dc, "has space", "x"));
        Assert.Throws<ArgumentException>(() => builder.Set(XmpNamespaces.Dc, "1digit", "x"));
        Assert.Throws<ArgumentException>(() => builder.Set(XmpNamespaces.Dc, "a:b", "x"));
        Assert.Throws<ArgumentException>(() => builder.Set(XmpNamespaces.Dc, "", "x"));
        Assert.Throws<ArgumentException>(() => builder.Set("", "format", "x"));
        Assert.Throws<ArgumentNullException>(() => builder.Set(XmpNamespaces.Dc, "format", (string)null!));
        Assert.Throws<ArgumentException>(() => builder.RegisterPrefix("http://example.com/other/", "dc"));
        Assert.Throws<ArgumentException>(() => builder.RegisterPrefix("http://example.com/other/", "bad prefix"));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.SetItems(XmpNamespaces.Dc, "subject", ["a"], XmpValueKind.Struct));
        Assert.Throws<ArgumentException>(() => XmpBuilder.From(XmpData.FromPacket("<not xmp"u8)));
        Assert.Empty(builder.Build().Properties);
    }

    // ---- IPTC ----

    [Theory]
    [InlineData("iptc_utf8.iim")]
    [InlineData("iptc_undeclared_utf8.iim")]
    [InlineData("iptc_latin1.iim")]
    [InlineData("iptc_big.iim")]
    public void Iptc_RebuiltFromABlock_HasTheSameText_AndIsUtf8(string file)
    {
        var original = IptcData.Read(Fixtures.Load(Folder, file))!;

        var rebuilt = IptcBuilder.From(original).Build();

        Assert.True(rebuilt.IsUtf8);
        Assert.Equal("UTF-8", rebuilt.Find(1, 90)!.Text);
        Assert.Equal(original.Where(e => e.Record == 2).Select(e => (e.DataSet, e.Text)), rebuilt.Where(e => e.Record == 2).Select(e => (e.DataSet, e.Text)));
        Assert.Equal(original.Caption, rebuilt.Caption);
        Assert.Equal(original.DateCreated, rebuilt.DateCreated);
        Assert.Equal(rebuilt.Data.ToArray(), IptcBuilder.From(rebuilt).Build().Data.ToArray());
    }

    [Fact]
    public void IptcBuilder_FromNothing_WritesWhatWasSet()
    {
        var iptc = new IptcBuilder()
            .Set(2, 5, "old title")
            .Set(2, 5, "Harbour \u2013 caf\u00E9")
            .Add(2, 80, "Ada")
            .Add(2, 80, "Bob")
            .SetKeywords(["one", "two"])
            .SetKeywords(["harbour", "dusk"])
            .Set(2, 120, new string('c', 40_000))
            .AddBytes(2, 231, [0xFF, 0xFE])
            .Set(2, 110, "to be removed")
            .Remove(2, 110)
            .Build();

        Assert.Equal("Harbour \u2013 caf\u00E9", iptc.ObjectName);
        Assert.Equal(["Ada", "Bob"], iptc.Bylines);
        Assert.Equal(["harbour", "dusk"], iptc.Keywords);
        Assert.Equal(40_000, iptc.Caption!.Length);
        Assert.Equal([0xFF, 0xFE], iptc.Find(2, 231)!.Bytes.ToArray());
        Assert.Null(iptc.Credit);
        Assert.Equal("4", iptc.Find(2, 0)!.Text);
        Assert.Equal([(1, 0), (1, 90), (2, 0)], iptc.Take(3).Select(e => ((int)e.Record, (int)e.DataSet)));
        Dump("built.iim", iptc.Data.ToArray());
    }

    [Fact]
    public void IptcBuilder_RefusesTheDatasetsItWritesItself()
    {
        var builder = new IptcBuilder();

        Assert.Throws<ArgumentException>(() => builder.Set(1, 90, "x"));
        Assert.Throws<ArgumentException>(() => builder.AddBytes(2, 0, [0, 2]));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.Set(0, 5, "x"));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.Set(10, 5, "x"));
        Assert.Equal(3, builder.Build().Count);
    }

    // ---- Without ----

    [Fact]
    public void Without_Gps_TakesThePlaceOutOfExifAndXmp_AndLeavesTheRest()
    {
        var read = ImageDecoder.ReadMetadata(Fixtures.Load(Folder, "icc_and_exif.jpg"));
        var withPlace = read with
        {
            Xmp = new XmpBuilder()
                .Set(XmpNamespaces.Exif, "GPSLatitude", "33,51.4227S")
                .Set(XmpNamespaces.Exif, "GPSLongitude", "151,12.9E")
                .Set(XmpNamespaces.Exif, "FNumber", "28/10")
                .SetLocalised(XmpNamespaces.Dc, "title", "Harbour")
                .Build()
        };
        Assert.NotNull(withPlace.Exif!.Gps);

        var without = withPlace.Without(MetadataKinds.Gps);

        Assert.Null(without.Exif!.Gps);
        Assert.DoesNotContain(without.Exif, e => e.Directory == ExifDirectory.Gps);
        Assert.Equal("Acme", without.Exif.Find("Make")!.Text);
        Assert.False(without.Exif.Thumbnail.IsEmpty);
        Assert.Equal(["exif:FNumber", "dc:title"], without.Xmp!.Properties.Select(p => p.Path));
        Assert.Same(read.IccProfile, without.IccProfile);

        // Read back from bytes, the place is gone there too.
        Assert.Null(ExifReader.Read(without.Exif.ToBlock())!.Gps);
        Assert.DoesNotContain("GPS", Encoding.UTF8.GetString(without.Xmp.Packet.Span));
    }

    [Fact]
    public void Without_EachKind_RemovesThatKindAlone()
    {
        var read = ImageDecoder.ReadMetadata(Fixtures.Load(Folder, "icc_and_exif.jpg")) with
        {
            Xmp = XmpData.FromPacket(Fixtures.Load(Folder, "xmp_canonical.xmp")),
            Iptc = IptcData.Read(Fixtures.Load(Folder, "iptc_utf8.iim"))
        };

        var gpsOnly = read.Without(MetadataKinds.Exif);
        Assert.All(gpsOnly.Exif!, e => Assert.Equal(ExifDirectory.Gps, e.Directory));
        Assert.True(gpsOnly.Exif!.Thumbnail.IsEmpty);
        Assert.NotNull(gpsOnly.Exif.Gps);

        Assert.Null(read.Without(MetadataKinds.Exif | MetadataKinds.Gps).Exif);
        Assert.Null(read.Without(MetadataKinds.Xmp).Xmp);
        Assert.Same(read.Xmp, read.Without(MetadataKinds.Gps).Xmp);
        Assert.Null(read.Without(MetadataKinds.IccProfile).IccProfile);
        Assert.Null(read.Without(MetadataKinds.Iptc).Iptc);
        Assert.True(read.Without(MetadataKinds.All).IsEmpty);
        Assert.Equal(read.Exif!.Count, read.Without(MetadataKinds.None).Exif!.Count);

        // XMP that cannot be read cannot be searched for a place, so it goes with the place.
        var unreadable = read with { Xmp = XmpData.FromPacket("<broken"u8) };
        Assert.Null(unreadable.Without(MetadataKinds.Gps).Xmp);
        Assert.NotNull(unreadable.Without(MetadataKinds.Iptc).Xmp);
    }

    // ---- helpers ----

    private static void AssertSameEntries(ExifData expected, ExifData actual)
    {
        Assert.Equal(
            expected.Select(e => (e.Directory, e.Tag, e.Name, e.Type, e.Count, Canonical.Sha256(e.Bytes.Span), e.Description)),
            actual.Select(e => (e.Directory, e.Tag, e.Name, e.Type, e.Count, Canonical.Sha256(e.Bytes.Span), e.Description)));
    }

    private static List<(string Path, XmpValueKind Kind, string? Value)> Flatten(XmpData xmp)
    {
        var nodes = new List<(string, XmpValueKind, string?)>();
        foreach (var property in xmp.Properties)
            Add(property);
        return nodes;

        void Add(XmpProperty property)
        {
            nodes.Add((property.Path, property.Kind, property.Value));
            foreach (var qualifier in property.Qualifiers)
                nodes.Add((qualifier.Path, qualifier.Kind, qualifier.Value));
            foreach (var child in property.Children)
                Add(child);
        }
    }

    private static byte[] ExifBlockOf(string pngFile)
    {
        var png = Fixtures.Load(Folder, pngFile);
        int at = png.AsSpan().IndexOf("eXIf"u8);
        int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at - 4));
        return png.AsSpan(at + 4, length).ToArray();
    }

    private static int OffsetOf(byte[] block, byte[] value)
    {
        int at = block.AsSpan().IndexOf(value);
        Assert.True(at >= 0, "The value is not in the block.");
        return at;
    }

    private static void WriteEntry(byte[] block, int at, ushort tag, ushort type, uint count, ReadOnlySpan<byte> value)
    {
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(at), tag);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(at + 2), type);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(at + 4), count);
        value.CopyTo(block.AsSpan(at + 8));
    }

    /// <summary>
    /// Writes a block for tests/fixtures/verify_metadata.py to check with other software, when
    /// TFM_IMAGING_METADATA_DUMP names a folder.
    /// </summary>
    private static void Dump(string name, byte[] data)
    {
        if (Environment.GetEnvironmentVariable("TFM_IMAGING_METADATA_DUMP") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, name), data);
        }
    }
}
