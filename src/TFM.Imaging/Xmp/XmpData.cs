using System.Globalization;
using System.Text;
using TFM.Imaging.Internal;
using TFM.Imaging.Xmp;

namespace TFM.Imaging;

/// <summary>The namespaces of the XMP schemas image files use most, for looking properties up.</summary>
public static class XmpNamespaces
{
    /// <summary>Dublin Core, prefix dc: title, description, creator, subject, rights.</summary>
    public const string Dc = "http://purl.org/dc/elements/1.1/";

    /// <summary>XMP basic, prefix xmp: CreateDate, ModifyDate, CreatorTool, Rating.</summary>
    public const string Xmp = "http://ns.adobe.com/xap/1.0/";

    /// <summary>XMP rights management, prefix xmpRights.</summary>
    public const string XmpRights = "http://ns.adobe.com/xap/1.0/rights/";

    /// <summary>XMP media management, prefix xmpMM.</summary>
    public const string XmpMM = "http://ns.adobe.com/xap/1.0/mm/";

    /// <summary>EXIF properties mirrored in XMP, prefix exif.</summary>
    public const string Exif = "http://ns.adobe.com/exif/1.0/";

    /// <summary>TIFF properties mirrored in XMP, prefix tiff.</summary>
    public const string Tiff = "http://ns.adobe.com/tiff/1.0/";

    /// <summary>Photoshop, prefix photoshop: Headline, City, Credit.</summary>
    public const string Photoshop = "http://ns.adobe.com/photoshop/1.0/";

    /// <summary>IPTC Core, prefix Iptc4xmpCore.</summary>
    public const string Iptc4XmpCore = "http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/";

    /// <summary>IPTC Extension, prefix Iptc4xmpExt.</summary>
    public const string Iptc4XmpExt = "http://iptc.org/std/Iptc4xmpExt/2008-02-29/";

    /// <summary>RDF itself, prefix rdf: the namespace of array items (rdf:li).</summary>
    public const string Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";

    /// <summary>XML itself, prefix xml: the namespace of the xml:lang qualifier.</summary>
    public const string Xml = XmlTokeniser.XmlNamespace;

    /// <summary>The note a JPEG's packet leaves when part of it is stored as Extended XMP, prefix xmpNote.</summary>
    internal const string XmpNote = "http://ns.adobe.com/xmp/note/";
}

/// <summary>The forms an XMP value takes.</summary>
public enum XmpValueKind
{
    /// <summary>A single text value.</summary>
    Simple,

    /// <summary>Named fields.</summary>
    Struct,

    /// <summary>An unordered list.</summary>
    Bag,

    /// <summary>An ordered list.</summary>
    Seq,

    /// <summary>Alternatives, most often the same text in several languages.</summary>
    Alt
}

/// <summary>
/// One XMP property, a field of a structure, an item of an array, or a qualifier: a name and a
/// value, which is text, fields or items.
/// </summary>
public sealed class XmpProperty
{
    private static readonly List<XmpProperty> None = [];

    private List<XmpProperty>? _children;
    private List<XmpProperty>? _qualifiers;

    internal XmpProperty(string namespaceUri, string prefix, string name)
    {
        Namespace = namespaceUri;
        Prefix = prefix;
        Name = name;
    }

    /// <summary>The namespace URI of the name; see <see cref="XmpNamespaces"/>.</summary>
    public string Namespace { get; }

    /// <summary>The prefix the packet uses for the namespace, for example "dc".</summary>
    public string Prefix { get; }

    /// <summary>The name within the namespace, for example "title". An array item's is "li".</summary>
    public string Name { get; }

    /// <summary>The form of the value.</summary>
    public XmpValueKind Kind { get; internal set; }

    /// <summary>The text of a <see cref="XmpValueKind.Simple"/> value; <see langword="null"/> for the other kinds.</summary>
    public string? Value { get; internal set; }

    /// <summary>The fields of a structure or the items of an array, in the packet's order; empty for a simple value.</summary>
    public IReadOnlyList<XmpProperty> Children => _children ?? None;

    /// <summary>What qualifies the value, such as the xml:lang of a language alternative.</summary>
    public IReadOnlyList<XmpProperty> Qualifiers => _qualifiers ?? None;

    /// <summary>The xml:lang qualifier, for example "x-default" or "en-AU"; <see langword="null"/> without one.</summary>
    public string? Language
    {
        get
        {
            foreach (var qualifier in Qualifiers)
            {
                if (qualifier.Name == "lang" && qualifier.Namespace == XmpNamespaces.Xml)
                    return qualifier.Value;
            }

            return null;
        }
    }

    /// <summary>
    /// Where the property is, in the notation XMP tools share: "dc:title", "dc:title[1]" for an
    /// array's first item, "exif:Flash/exif:Fired" for a field, "dc:title[1]/@xml:lang" for a qualifier.
    /// </summary>
    public string Path
    {
        get
        {
            if (Parent is null)
                return QualifiedName;
            if (IsQualifier)
                return $"{Parent.Path}/@{QualifiedName}";
            return Parent.Kind == XmpValueKind.Struct
                ? $"{Parent.Path}/{QualifiedName}"
                : string.Create(CultureInfo.InvariantCulture, $"{Parent.Path}[{Index}]");
        }
    }

    internal XmpProperty? Parent { get; private set; }

    internal bool IsQualifier { get; private set; }

    /// <summary>The position among an array's items, from 1.</summary>
    internal int Index { get; private set; }

    internal List<XmpProperty> ChildList => _children ??= [];

    internal string QualifiedName => Prefix.Length == 0 ? Name : $"{Prefix}:{Name}";

    public override string ToString() => Kind == XmpValueKind.Simple
        ? $"{Path} = {Value}"
        : $"{Path} ({Kind}, {Children.Count})";

    internal void AddChild(XmpProperty child)
    {
        child.Parent = this;
        ChildList.Add(child);
        child.Index = ChildList.Count;
    }

    internal void AddQualifier(XmpProperty qualifier)
    {
        qualifier.Parent = this;
        qualifier.IsQualifier = true;
        (_qualifiers ??= []).Add(qualifier);
    }

    /// <summary>Takes over another property's value: its kind, text and children.</summary>
    internal void TakeValueOf(XmpProperty other)
    {
        Kind = other.Kind;
        Value = other.Value;
        _children = null;
        foreach (var child in other.Children)
            AddChild(child);
        foreach (var qualifier in other.Qualifiers)
            AddQualifier(qualifier);
    }
}

/// <summary>
/// The XMP metadata of an image: the packet as the file stores it, and the properties it holds.
/// </summary>
/// <remarks>
/// The packet is parsed the first time a property is asked for, so carrying XMP from one file to
/// another costs no parsing. A packet that is not well formed, or uses XML a packet has no need
/// for (a document type declaration, for one), has no properties and <see cref="IsReadable"/>
/// false; its bytes are still here to be carried.
/// </remarks>
public sealed class XmpData
{
    private readonly byte[] _packet;
    private readonly (string Guid, byte[] Data)[] _extensions;
    private XmpProperty[]? _properties;
    private bool _readable;

    private XmpData(byte[] packet, (string Guid, byte[] Data)[] extensions)
    {
        _packet = packet;
        _extensions = extensions;
    }

    /// <summary>Takes a copy of a packet. Nothing is parsed yet, so this never fails.</summary>
    public static XmpData FromPacket(ReadOnlySpan<byte> packet) => new(packet.ToArray(), []);

    /// <summary>
    /// A packet and the Extended XMP a JPEG stored beside it: each extension is the rest of a
    /// packet too large for one segment, identified by the GUID the main packet names.
    /// </summary>
    internal static XmpData FromOwned(byte[] packet, (string Guid, byte[] Data)[] extensions) => new(packet, extensions);

    /// <summary>The packet as stored: XML, with its <c>xpacket</c> wrapper when the file has one.</summary>
    public ReadOnlyMemory<byte> Packet => _packet;

    /// <summary>Whether a JPEG stored part of the metadata beside the packet, as Extended XMP.</summary>
    internal bool HasExtensions => _extensions.Length > 0;

    /// <summary>
    /// The metadata as one packet, for a container that holds XMP whole: the packet itself, or,
    /// when a JPEG had split it, one rebuilt from all its properties. An unreadable packet is
    /// given as it is.
    /// </summary>
    internal ReadOnlyMemory<byte> WholePacket =>
        HasExtensions && IsReadable ? XmpBuilder.From(this).Build().Packet : _packet;

    /// <summary>Whether the packet could be read. When not, there are no properties.</summary>
    public bool IsReadable
    {
        get
        {
            _ = Properties;
            return _readable;
        }
    }

    /// <summary>The top-level properties, in the packet's order.</summary>
    public IReadOnlyList<XmpProperty> Properties => _properties ??= Parse();

    /// <summary>The top-level property with this namespace and name, or <see langword="null"/>.</summary>
    public XmpProperty? Find(string namespaceUri, string name)
    {
        foreach (var property in Properties)
        {
            if (property.Name == name && property.Namespace == namespaceUri)
                return property;
        }

        return null;
    }

    /// <summary>
    /// A property's value as one text: a simple value itself, the default language of a language
    /// alternative, the first item of any other array. <see langword="null"/> when the property is
    /// missing or a structure.
    /// </summary>
    public string? GetText(string namespaceUri, string name) => GetLocalisedText(namespaceUri, name);

    /// <summary>
    /// The text of a language alternative in a language: that language exactly, else the same
    /// language of another region ("en-AU" for "en"), else the default ("x-default"), else the
    /// first there is. Languages compare without regard to case.
    /// </summary>
    public string? GetLocalisedText(string namespaceUri, string name, string language = "x-default")
    {
        var property = Find(namespaceUri, name);
        if (property is null)
            return null;
        if (property.Kind == XmpValueKind.Simple)
            return property.Value;
        if (property.Kind == XmpValueKind.Struct || property.Children.Count == 0)
            return null;

        XmpProperty? sameLanguage = null, fallback = null;
        string primary = language.Split('-')[0];
        foreach (var item in property.Children)
        {
            string? itemLanguage = item.Language;
            if (itemLanguage is null)
                continue;
            if (string.Equals(itemLanguage, language, StringComparison.OrdinalIgnoreCase))
                return item.Value;
            if (sameLanguage is null && string.Equals(itemLanguage.Split('-')[0], primary, StringComparison.OrdinalIgnoreCase))
                sameLanguage = item;
            if (fallback is null && string.Equals(itemLanguage, "x-default", StringComparison.OrdinalIgnoreCase))
                fallback = item;
        }

        return (sameLanguage ?? fallback ?? property.Children[0]).Value;
    }

    /// <summary>The texts of an array's items, or of a simple value as a list of one; empty when missing.</summary>
    public IReadOnlyList<string> GetItems(string namespaceUri, string name)
    {
        var property = Find(namespaceUri, name);
        if (property is null)
            return [];
        if (property.Kind == XmpValueKind.Simple)
            return property.Value is { } single ? [single] : [];

        var items = new List<string>(property.Children.Count);
        foreach (var item in property.Children)
        {
            if (item.Value is { } value)
                items.Add(value);
        }

        return items;
    }

    /// <summary>dc:title in the default language.</summary>
    public string? Title => GetLocalisedText(XmpNamespaces.Dc, "title");

    /// <summary>dc:description in the default language.</summary>
    public string? Description => GetLocalisedText(XmpNamespaces.Dc, "description");

    /// <summary>dc:creator: who made the image.</summary>
    public IReadOnlyList<string> Creators => GetItems(XmpNamespaces.Dc, "creator");

    /// <summary>dc:subject: keywords.</summary>
    public IReadOnlyList<string> Keywords => GetItems(XmpNamespaces.Dc, "subject");

    /// <summary>dc:rights in the default language: the copyright notice.</summary>
    public string? Rights => GetLocalisedText(XmpNamespaces.Dc, "rights");

    /// <summary>xmp:CreatorTool: the software that made the file.</summary>
    public string? CreatorTool => GetText(XmpNamespaces.Xmp, "CreatorTool");

    /// <summary>xmp:Rating, usually 0 to 5, -1 for rejected.</summary>
    public double? Rating =>
        double.TryParse(GetText(XmpNamespaces.Xmp, "Rating"), NumberStyles.Float, CultureInfo.InvariantCulture, out double rating) ? rating : null;

    /// <summary>
    /// xmp:CreateDate. XMP dates may leave out the time, or the offset from UTC; the offset is then
    /// zero, which means unknown.
    /// </summary>
    public DateTimeOffset? CreateDate => TryParseDate(GetText(XmpNamespaces.Xmp, "CreateDate"), out var date) ? date : null;

    /// <summary>xmp:ModifyDate; see <see cref="CreateDate"/>.</summary>
    public DateTimeOffset? ModifyDate => TryParseDate(GetText(XmpNamespaces.Xmp, "ModifyDate"), out var date) ? date : null;

    public override string ToString() => IsReadable ? $"{Properties.Count} XMP properties" : "XMP (not readable)";

    /// <summary>
    /// Reads an XMP date: the ISO 8601 forms the specification allows, from a year alone to a
    /// time with fractions of a second and an offset ("2024", "2024-03", "2024-03-09",
    /// "2024-03-09T17:45+10:00", "2024-03-09T17:45:30.25Z").
    /// </summary>
    public static bool TryParseDate(string? text, out DateTimeOffset date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var span = text.AsSpan().Trim();
        var offset = TimeSpan.Zero;
        int timeAt = span.IndexOf('T');
        if (timeAt >= 0)
        {
            var time = span[(timeAt + 1)..];
            int zone = time.IndexOfAny('Z', '+', '-');
            if (zone >= 0)
            {
                var zoneText = time[zone..];
                if (!(zoneText is "Z") &&
                    !(zoneText.Length == 6 && zoneText[3] == ':' &&
                      TimeSpan.TryParseExact(zoneText[1..], "hh\\:mm", CultureInfo.InvariantCulture, out offset)))
                {
                    return false;
                }

                if (zoneText[0] == '-')
                    offset = -offset;
                span = span[..(timeAt + 1 + zone)];
            }
        }

        string[] formats =
        [
            "yyyy", "yyyy-MM", "yyyy-MM-dd", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFF"
        ];
        if (!DateTime.TryParseExact(span, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return false;

        if (MetadataDates.Create(local, offset) is not { } created)
            return false;

        date = created;
        return true;
    }

    private XmpProperty[] Parse()
    {
        var properties = new List<XmpProperty>();
        if (!XmpReader.TryRead(Decode(_packet), properties))
            return [];

        // A JPEG that could not fit its packet in one segment names the rest by GUID. The rest's
        // properties belong with the main packet's, and the note is then bookkeeping; when the
        // rest is not there, the note stays as the sign that part of the packet is missing.
        int note = properties.FindIndex(p => p.Name == "HasExtendedXMP" && p.Namespace == XmpNamespaces.XmpNote);
        if (note >= 0)
        {
            string? guid = properties[note].Value;
            foreach (var (candidate, data) in _extensions)
            {
                if (string.Equals(candidate, guid, StringComparison.OrdinalIgnoreCase))
                {
                    var extended = new List<XmpProperty>();
                    if (XmpReader.TryRead(Decode(data), extended))
                    {
                        properties.RemoveAt(note);
                        properties.AddRange(extended);
                    }

                    break;
                }
            }
        }

        _readable = true;
        return [.. properties];
    }

    /// <summary>
    /// The packet as text. XMP is UTF-8 almost always; UTF-16 and UTF-32 are allowed and are told
    /// apart by a byte order mark, or by the zero bytes around the first "&lt;".
    /// </summary>
    private static string Decode(ReadOnlySpan<byte> packet)
    {
        Encoding encoding = Encoding.UTF8;
        if (packet.Length >= 4)
        {
            if (packet.StartsWith<byte>([0x00, 0x00, 0xFE, 0xFF]) || packet.StartsWith<byte>([0x00, 0x00, 0x00, 0x3C]))
                encoding = new UTF32Encoding(bigEndian: true, byteOrderMark: false);
            else if (packet.StartsWith<byte>([0xFF, 0xFE, 0x00, 0x00]) || packet.StartsWith<byte>([0x3C, 0x00, 0x00, 0x00]))
                encoding = Encoding.UTF32;
            else if (packet.StartsWith<byte>([0xFE, 0xFF]) || packet.StartsWith<byte>([0x00, 0x3C]))
                encoding = Encoding.BigEndianUnicode;
            else if (packet.StartsWith<byte>([0xFF, 0xFE]) || packet.StartsWith<byte>([0x3C, 0x00]))
                encoding = Encoding.Unicode;
        }

        string text = encoding.GetString(packet);
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }
}
