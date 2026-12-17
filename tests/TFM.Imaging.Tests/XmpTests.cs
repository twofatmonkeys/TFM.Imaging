using System.Globalization;
using System.Text;

namespace TFM.Imaging.Tests;

/// <summary>
/// XMP against tests/fixtures/metadata: xmp_packets.py writes one model of properties in each
/// spelling RDF/XML allows, so what must be read is the model, and images carry the packet in
/// every container.
/// </summary>
public class XmpTests
{
    private const string Folder = "metadata";

    public static TheoryData<string> Packets() => With("xmp", "packet");

    public static TheoryData<string> Images() => With("xmpPacket", null);

    [Theory]
    [MemberData(nameof(Packets))]
    public void Packet_ReadsAsTheModel_HoweverItIsSpelt(string file)
    {
        var xmp = XmpData.FromPacket(Fixtures.Load(Folder, file));

        Assert.True(xmp.IsReadable);
        AssertMatches(Fixtures.Manifest(Folder)[file].GetProperty("xmp"), xmp);
    }

    [Theory]
    [MemberData(nameof(Images))]
    public void ImagePacket_IsFoundAndRead(string file)
    {
        var entry = Fixtures.Manifest(Folder)[file];
        var bytes = Fixtures.Load(Folder, file);

        var metadata = ImageDecoder.ReadMetadata(bytes);

        Assert.NotNull(metadata.Xmp);
        Assert.Equal(Fixtures.Load(Folder, entry.GetProperty("xmpPacket").GetString()!), metadata.Xmp.Packet.ToArray());
        Assert.True(metadata.Xmp.IsReadable);
        AssertMatches(entry.GetProperty("xmp"), metadata.Xmp);
        Assert.Contains("XMP", metadata.ToString());

        var without = ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { Kinds = MetadataKinds.Exif | MetadataKinds.IccProfile });
        Assert.Null(without.Xmp);

        var tooSmall = ImageDecoder.ReadMetadata(bytes, new MetadataReadOptions { MaxBlockBytes = 100 });
        Assert.Null(tooSmall.Xmp);
    }

    [Fact]
    public void ExtendedXmp_WithAPartMissing_GivesTheMainPacketAlone()
    {
        var jpeg = Fixtures.Load(Folder, "xmp_extended.jpg");
        var all = ImageDecoder.ReadMetadata(jpeg).Xmp!;
        Assert.NotNull(all.Find("http://example.com/ns/test/1.0/", "Big"));
        Assert.Null(all.Find("http://example.com/ns/test/1.0/", "Stale"));
        Assert.Null(all.Find("http://ns.adobe.com/xmp/note/", "HasExtendedXMP"));

        // Break the first extension segment's prefix: its packet is then incomplete.
        int at = jpeg.AsSpan().IndexOf("http://ns.adobe.com/xmp/extension/"u8);
        jpeg[at] = (byte)'x';
        var partial = ImageDecoder.ReadMetadata(jpeg).Xmp!;

        Assert.True(partial.IsReadable);
        Assert.Equal("Harbour at dusk", partial.Title);
        Assert.Null(partial.Find("http://example.com/ns/test/1.0/", "Big"));
        Assert.NotNull(partial.Find("http://ns.adobe.com/xmp/note/", "HasExtendedXMP"));
        Assert.Null(partial.CreateDate);
    }

    [Fact]
    public void UnreadablePacket_KeepsItsBytes_AndHasNoProperties()
    {
        var packet = Encoding.UTF8.GetBytes("<x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF>not closed");

        var xmp = XmpData.FromPacket(packet);

        Assert.False(xmp.IsReadable);
        Assert.Empty(xmp.Properties);
        Assert.Null(xmp.Title);
        Assert.Empty(xmp.Keywords);
        Assert.Equal(packet, xmp.Packet.ToArray());
        Assert.Contains("not readable", xmp.ToString());
    }

    [Theory]
    [InlineData("<!DOCTYPE x [<!ENTITY a 'aaaa'>]>")]
    [InlineData("<!DOCTYPE x SYSTEM 'http://example.com/x.dtd'>")]
    public void DocumentTypeDeclaration_IsRefused(string declaration)
    {
        string packet = declaration + Rdf("<rdf:Description rdf:about='' xmlns:dc='http://purl.org/dc/elements/1.1/' dc:format='image/jpeg'/>");

        Assert.False(XmpData.FromPacket(Encoding.UTF8.GetBytes(packet)).IsReadable);
        Assert.True(XmpData.FromPacket(Encoding.UTF8.GetBytes(packet[declaration.Length..])).IsReadable);
    }

    [Fact]
    public void UndefinedEntity_IsRefused_PredefinedAndNumericAreResolved()
    {
        const string Dc = "xmlns:dc='http://purl.org/dc/elements/1.1/'";
        var good = XmpData.FromPacket(Encoding.UTF8.GetBytes(Rdf($"<rdf:Description {Dc}><dc:format>a &lt;b&gt; &amp; &#169; &#x1F600; &quot;c&apos;</dc:format></rdf:Description>")));
        var bad = XmpData.FromPacket(Encoding.UTF8.GetBytes(Rdf($"<rdf:Description {Dc}><dc:format>&nbsp;</dc:format></rdf:Description>")));

        Assert.Equal("a <b> & \u00A9 \U0001F600 \"c'", good.GetText(XmpNamespaces.Dc, "format"));
        Assert.False(bad.IsReadable);
    }

    [Fact]
    public void FormsThatAreNotXmp_ArePassedOver_AndTheRestIsRead()
    {
        const string Ns = "xmlns:t='http://example.com/t/'";
        string packet = Rdf(
            $"<rdf:Description {Ns}>" +
            "<t:Literal rdf:parseType='Literal'><b>bold</b></t:Literal>" +
            "<t:Collection rdf:parseType='Collection'><rdf:Description/></t:Collection>" +
            "<t:Two><rdf:Bag><rdf:li>a</rdf:li><t:notAnItem>x</t:notAnItem><rdf:li>b</rdf:li></rdf:Bag><rdf:Seq><rdf:li>second node</rdf:li></rdf:Seq></t:Two>" +
            "<t:Empty/>" +
            "<t:Cdata><![CDATA[<raw> & ]]>text</t:Cdata>" +
            "</rdf:Description>");

        var xmp = XmpData.FromPacket(Encoding.UTF8.GetBytes(packet));

        Assert.True(xmp.IsReadable);
        Assert.Equal(["Two", "Empty", "Cdata"], xmp.Properties.Select(p => p.Name));
        Assert.Equal(["a", "b"], xmp.GetItems("http://example.com/t/", "Two"));
        Assert.Equal(XmpValueKind.Bag, xmp.Find("http://example.com/t/", "Two")!.Kind);
        Assert.Equal(string.Empty, xmp.GetText("http://example.com/t/", "Empty"));
        Assert.Equal("<raw> & text", xmp.GetText("http://example.com/t/", "Cdata"));
    }

    [Fact]
    public void TypedNodeAndDefaultNamespace_AreRead()
    {
        // The property is in the default namespace; its value is a typed node, a structure.
        string packet = "<rdf:RDF xmlns:rdf='http://www.w3.org/1999/02/22-rdf-syntax-ns#'>" +
            "<rdf:Description xmlns='http://example.com/d/' xmlns:t='http://example.com/t/'>" +
            "<Thing><t:Kind t:size='3'><t:name>n</t:name></t:Kind></Thing>" +
            "</rdf:Description></rdf:RDF>";

        var thing = XmpData.FromPacket(Encoding.UTF8.GetBytes(packet)).Find("http://example.com/d/", "Thing")!;

        Assert.Equal(XmpValueKind.Struct, thing.Kind);
        Assert.Equal(["Thing/t:size", "Thing/t:name"], thing.Children.Select(c => c.Path));
        Assert.Equal(["3", "n"], thing.Children.Select(c => c.Value));
    }

    [Theory]
    [InlineData("<Unqualified>x</Unqualified>")]
    [InlineData("<t:Fine><rdf:Description><NoNamespace>x</NoNamespace></rdf:Description></t:Fine>")]
    [InlineData("<t:Li)nk>x</t:Li)nk>")]
    [InlineData("<t:Fine t:bad\uFFFDname='x'/>")]
    public void NamesThatCouldNotBeWrittenBack_MakeThePacketUnreadable(string property)
    {
        // Found by fuzzing: such a packet used to read, and rebuilding it (to split it for a
        // JPEG, or to take the place out of it) then threw ArgumentException.
        var xmp = XmpData.FromPacket(Encoding.UTF8.GetBytes(Rdf($"<rdf:Description xmlns:t='http://example.com/t/'>{property}</rdf:Description>")));

        Assert.False(xmp.IsReadable);
        Assert.Throws<ArgumentException>(() => XmpBuilder.From(xmp));

        using var picture = new PixelImage(4, 4, PixelLayout.Rgb8);
        byte[] png = ImageEncoder.EncodePng(picture, new PngEncodeOptions { Metadata = new ImageMetadata { Xmp = xmp } });
        Assert.Null(ImageDecoder.ReadMetadata(MetadataRewriter.Strip(png, MetadataKinds.Gps)).Xmp);
        Assert.NotNull(ImageRenderer.Render(png, new RenderOptions { Format = ImageFormat.Png, Metadata = MetadataKinds.All }).Bytes);
    }

    [Fact]
    public void EveryReadablePacket_CanBeRebuilt()
    {
        // The other side of the same promise, over mutations of a packet with every form in it.
        var original = Fixtures.Load(Folder, "xmp_compact.xmp");
        var random = new Random(77);
        int rebuilt = 0;
        for (int i = 0; i < 4000; i++)
        {
            var mutated = (byte[])original.Clone();
            for (int c = 1 + random.Next(3); c > 0; c--)
                mutated[random.Next(mutated.Length)] = (byte)random.Next(256);

            var xmp = XmpData.FromPacket(mutated);
            if (!xmp.IsReadable)
                continue;

            Assert.True(XmpBuilder.From(xmp).Build().IsReadable);
            rebuilt++;
        }

        Assert.True(rebuilt > 100);
    }

    [Fact]
    public void DeepNesting_IsRefused_NotFollowed()
    {
        var builder = new StringBuilder("<rdf:Description xmlns:t='http://example.com/t/'>");
        for (int i = 0; i < 200; i++)
            builder.Append("<t:a rdf:parseType='Resource'>");
        builder.Append("<t:b>x</t:b>");
        for (int i = 0; i < 200; i++)
            builder.Append("</t:a>");
        builder.Append("</rdf:Description>");

        Assert.False(XmpData.FromPacket(Encoding.UTF8.GetBytes(Rdf(builder.ToString()))).IsReadable);
    }

    [Fact]
    public void TooManyProperties_AreRefused()
    {
        var builder = new StringBuilder("<rdf:Description xmlns:t='http://example.com/t/'><t:a><rdf:Bag>");
        for (int i = 0; i < 100_001; i++)
            builder.Append("<rdf:li/>");
        builder.Append("</rdf:Bag></t:a></rdf:Description>");

        Assert.False(XmpData.FromPacket(Encoding.UTF8.GetBytes(Rdf(builder.ToString()))).IsReadable);
    }

    [Theory]
    [InlineData("2024", "2024-01-01T00:00:00+00:00")]
    [InlineData("2024-03", "2024-03-01T00:00:00+00:00")]
    [InlineData("2024-03-09", "2024-03-09T00:00:00+00:00")]
    [InlineData("2024-03-09T17:45", "2024-03-09T17:45:00+00:00")]
    [InlineData("2024-03-09T17:45Z", "2024-03-09T17:45:00+00:00")]
    [InlineData("2024-03-09T17:45:30-05:30", "2024-03-09T17:45:30-05:30")]
    [InlineData("2024-03-09T17:45:30.25+10:00", "2024-03-09T17:45:30.25+10:00")]
    [InlineData(" 2024-03-09T17:45:30 ", "2024-03-09T17:45:30+00:00")]
    [InlineData("0001-01-01T00:00+10:00", null)]
    [InlineData("2024-03-09T17:45+23:59", null)]
    [InlineData("2024-13-09", null)]
    [InlineData("2024-03-09T17:45:30+1000", null)]
    [InlineData("yesterday", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Dates_AreTheIsoFormsXmpAllows(string? text, string? expected)
    {
        bool parsed = XmpData.TryParseDate(text, out var date);

        Assert.Equal(expected is not null, parsed);
        if (expected is not null)
        {
            var want = DateTimeOffset.Parse(expected, CultureInfo.InvariantCulture);
            Assert.Equal(want, date);
            Assert.Equal(want.Offset, date.Offset);
        }
    }

    [Theory]
    [MemberData(nameof(Packets))]
    public void MutatedPacket_NeverThrows(string file)
    {
        var original = Fixtures.Load(Folder, file);
        var random = new Random(original.Length);

        for (int i = 0; i < 1500; i++)
        {
            var mutated = (byte[])original.Clone();
            int changes = 1 + random.Next(5);
            for (int c = 0; c < changes; c++)
                mutated[random.Next(mutated.Length)] = (byte)"<>&;\"'/=: x\0"[random.Next(12)];

            var xmp = XmpData.FromPacket(mutated.AsSpan(0, random.Next(3) == 0 ? random.Next(mutated.Length) : mutated.Length));
            foreach (var property in xmp.Properties)
            {
                _ = property.Path;
                _ = property.ToString();
            }

            _ = xmp.Title;
            _ = xmp.CreateDate;
            _ = xmp.Keywords;
        }
    }

    private static string Rdf(string body) =>
        $"<x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF xmlns:rdf='http://www.w3.org/1999/02/22-rdf-syntax-ns#'>{body}</rdf:RDF></x:xmpmeta>";

    private static void AssertMatches(JsonElement expected, XmpData xmp)
    {
        var actual = new List<(string Path, string Kind, string? Value)>();
        foreach (var property in xmp.Properties)
            Flatten(property, actual);

        var want = expected.GetProperty("properties").EnumerateArray()
            .Select(n => (n.GetProperty("path").GetString()!, n.GetProperty("kind").GetString()!, n.GetProperty("value").GetString()))
            .ToList();
        Assert.Equal(want, actual);

        var summary = expected.GetProperty("summary");
        Assert.Equal(summary.GetProperty("title").GetString(), xmp.Title);
        Assert.Equal(summary.GetProperty("description").GetString(), xmp.Description);
        Assert.Equal(summary.GetProperty("creators").EnumerateArray().Select(c => c.GetString()), xmp.Creators);
        Assert.Equal(summary.GetProperty("keywords").EnumerateArray().Select(c => c.GetString()), xmp.Keywords);
        Assert.Equal(summary.GetProperty("rights").GetString(), xmp.Rights);
        Assert.Equal(summary.GetProperty("creatorTool").GetString(), xmp.CreatorTool);
        Assert.Equal(summary.GetProperty("rating").ValueKind == JsonValueKind.Null ? null : summary.GetProperty("rating").GetDouble(), xmp.Rating);
        Assert.Equal(
            summary.GetProperty("createDate").GetString() is { } date ? DateTimeOffset.Parse(date, CultureInfo.InvariantCulture) : null,
            xmp.CreateDate);
        foreach (var language in summary.GetProperty("localisedTitle").EnumerateObject())
            Assert.Equal(language.Value.GetString(), xmp.GetLocalisedText(XmpNamespaces.Dc, "title", language.Name));
    }

    /// <summary>A property, its qualifiers, then what it holds: the order the generator flattens its model in.</summary>
    private static void Flatten(XmpProperty property, List<(string, string, string?)> into)
    {
        into.Add((property.Path, property.Kind.ToString(), property.Value));
        foreach (var qualifier in property.Qualifiers)
            into.Add((qualifier.Path, qualifier.Kind.ToString(), qualifier.Value));
        foreach (var child in property.Children)
            Flatten(child, into);
    }

    private static TheoryData<string> With(string property, string? outcome)
    {
        var data = new TheoryData<string>();
        foreach (var (file, entry) in Fixtures.Manifest(Folder).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (entry.TryGetProperty(property, out _) && (outcome is null || entry.GetProperty("outcome").GetString() == outcome))
                data.Add(file);
        }

        return data;
    }
}
