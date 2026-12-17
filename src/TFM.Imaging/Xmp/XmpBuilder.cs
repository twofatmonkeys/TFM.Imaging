using System.Globalization;
using System.Text;
using TFM.Imaging.Internal;
using TFM.Imaging.Xmp;

namespace TFM.Imaging;

/// <summary>
/// Builds XMP metadata: from nothing, or from a packet a file carries with some of it changed or
/// removed. <see cref="Build"/> writes a packet and gives it as an <see cref="XmpData"/>, which
/// an encoder can embed.
/// </summary>
/// <remarks>
/// Properties are named by namespace URI and name. The packet is written in the canonical form
/// of the XMP specification: one <c>rdf:Description</c>, every property an element. Prefixes
/// are the usual ones for the namespaces in <see cref="XmpNamespaces"/>, the ones the source
/// packet used for others, and otherwise whatever <see cref="RegisterPrefix"/> was told.
/// </remarks>
public sealed class XmpBuilder
{
    private readonly List<XmpProperty> _properties = [];
    private readonly Dictionary<string, string> _prefixes = new(StringComparer.Ordinal)
    {
        [XmpNamespaces.Dc] = "dc",
        [XmpNamespaces.Xmp] = "xmp",
        [XmpNamespaces.XmpRights] = "xmpRights",
        [XmpNamespaces.XmpMM] = "xmpMM",
        [XmpNamespaces.Exif] = "exif",
        [XmpNamespaces.Tiff] = "tiff",
        [XmpNamespaces.Photoshop] = "photoshop",
        [XmpNamespaces.Iptc4XmpCore] = "Iptc4xmpCore",
        [XmpNamespaces.Iptc4XmpExt] = "Iptc4xmpExt",
        [XmpNamespaces.XmpNote] = "xmpNote",
        [XmpNamespaces.Rdf] = "rdf",
        [XmpNamespaces.Xml] = "xml"
    };

    /// <summary>An empty builder.</summary>
    public XmpBuilder()
    {
    }

    /// <summary>A builder holding every property of <paramref name="source"/>.</summary>
    /// <exception cref="ArgumentException">
    /// The packet is not readable, so there are no properties to edit; carry its
    /// <see cref="XmpData.Packet"/> unchanged instead.
    /// </exception>
    public static XmpBuilder From(XmpData source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.IsReadable)
            throw new ArgumentException("The packet cannot be read, so it cannot be edited.", nameof(source));

        var builder = new XmpBuilder();
        foreach (var property in source.Properties)
            builder._properties.Add(builder.Copy(property));
        return builder;
    }

    /// <summary>
    /// Says which prefix to write a namespace with. A prefix already used for another namespace
    /// is refused.
    /// </summary>
    public XmpBuilder RegisterPrefix(string namespaceUri, string prefix)
    {
        ArgumentException.ThrowIfNullOrEmpty(namespaceUri);
        CheckName(prefix, nameof(prefix));
        foreach (var (uri, used) in _prefixes)
        {
            if (used == prefix && uri != namespaceUri)
                throw new ArgumentException($"The prefix '{prefix}' is already used for {uri}.", nameof(prefix));
        }

        _prefixes[namespaceUri] = prefix;
        return this;
    }

    /// <summary>Sets a simple property, replacing any with its name.</summary>
    public XmpBuilder Set(string namespaceUri, string name, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var property = New(namespaceUri, name);
        property.Value = value;
        return Replace(property);
    }

    /// <summary>Sets a date property, written as XMP writes dates: ISO 8601 with the offset from UTC.</summary>
    public XmpBuilder SetDate(string namespaceUri, string name, DateTimeOffset value) => Set(namespaceUri, name,
        value.ToString(value.Millisecond == 0 ? "yyyy-MM-dd'T'HH:mm:sszzz" : "yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture));

    /// <summary>
    /// Sets the text of a language alternative for one language, keeping the others: "x-default"
    /// (the default) is the text shown when no language is asked for. A property of another kind
    /// with this name is replaced.
    /// </summary>
    public XmpBuilder SetLocalised(string namespaceUri, string name, string value, string language = "x-default")
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentException.ThrowIfNullOrEmpty(language);

        var existing = Find(namespaceUri, name);
        var property = New(namespaceUri, name);
        property.Kind = XmpValueKind.Alt;

        // The default language goes first, as the specification asks.
        var items = new List<(string Language, string Value)>();
        if (existing is { Kind: XmpValueKind.Alt })
        {
            foreach (var item in existing.Children)
            {
                if (item.Language is { } itemLanguage && item.Value is { } itemValue &&
                    !string.Equals(itemLanguage, language, StringComparison.OrdinalIgnoreCase))
                {
                    items.Add((itemLanguage, itemValue));
                }
            }
        }

        if (string.Equals(language, "x-default", StringComparison.OrdinalIgnoreCase))
            items.Insert(0, (language, value));
        else
            items.Add((language, value));

        foreach (var (itemLanguage, itemValue) in items)
        {
            var item = new XmpProperty(XmpNamespaces.Rdf, "rdf", "li") { Value = itemValue };
            item.AddQualifier(new XmpProperty(XmpNamespaces.Xml, "xml", "lang") { Value = itemLanguage });
            property.AddChild(item);
        }

        return Replace(property);
    }

    /// <summary>
    /// Sets an array of texts: a <see cref="XmpValueKind.Bag"/> when order means nothing
    /// (keywords), a <see cref="XmpValueKind.Seq"/> when it does (authors).
    /// </summary>
    public XmpBuilder SetItems(string namespaceUri, string name, IEnumerable<string> values, XmpValueKind kind = XmpValueKind.Bag)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (kind is not (XmpValueKind.Bag or XmpValueKind.Seq or XmpValueKind.Alt))
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "An array is a Bag, a Seq or an Alt.");

        var property = New(namespaceUri, name);
        property.Kind = kind;
        foreach (string value in values)
        {
            ArgumentNullException.ThrowIfNull(value, nameof(values));
            property.AddChild(new XmpProperty(XmpNamespaces.Rdf, "rdf", "li") { Value = value });
        }

        return Replace(property);
    }

    /// <summary>Sets a structure of simple fields.</summary>
    public XmpBuilder SetStruct(string namespaceUri, string name, params (string Namespace, string Name, string Value)[] fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var property = New(namespaceUri, name);
        property.Kind = XmpValueKind.Struct;
        foreach (var (fieldNamespace, fieldName, value) in fields)
        {
            ArgumentNullException.ThrowIfNull(value, nameof(fields));
            var field = New(fieldNamespace, fieldName);
            field.Value = value;
            property.AddChild(field);
        }

        return Replace(property);
    }

    /// <summary>Copies a property, with everything it holds, from other metadata, replacing any with its name.</summary>
    public XmpBuilder Set(XmpProperty property)
    {
        ArgumentNullException.ThrowIfNull(property);
        return Replace(Copy(property));
    }

    /// <summary>Removes a top-level property, if it is there.</summary>
    public XmpBuilder Remove(string namespaceUri, string name)
    {
        _properties.RemoveAll(p => p.Name == name && p.Namespace == namespaceUri);
        return this;
    }

    /// <summary>Writes the packet. The builder can go on being used.</summary>
    public XmpData Build() => XmpData.FromOwned(XmpWriter.Write(_properties, _prefixes), []);

    /// <summary>
    /// The packet split for a JPEG, whose segments hold 65,502 bytes of packet at most (XMP
    /// specification Part 3, section 1.1.3.1): a main packet that fits, and the rest as an
    /// Extended XMP packet named by the MD5 of its bytes, which the main packet records in
    /// xmpNote:HasExtendedXMP. The largest properties are moved first, so that the main packet
    /// keeps as many as it can for readers that do not follow the note.
    /// </summary>
    internal (byte[] Main, byte[]? Extended, string? Guid) BuildForJpeg(int limit)
    {
        Remove(XmpNamespaces.XmpNote, "HasExtendedXMP");
        byte[] whole = XmpWriter.Write(_properties, _prefixes);
        if (whole.Length <= limit)
            return (whole, null, null);

        var main = new List<XmpProperty>(_properties);
        var extended = new List<XmpProperty>();
        var note = New(XmpNamespaces.XmpNote, "HasExtendedXMP");
        note.Value = new string('0', 32);
        main.Add(note);

        var bySize = _properties
            .Select(p => (Property: p, Size: XmpWriter.Write([p], _prefixes, wrapper: false).Length))
            .OrderByDescending(p => p.Size)
            .ToList();
        foreach (var (property, _) in bySize)
        {
            if (XmpWriter.Write(main, _prefixes).Length <= limit)
                break;
            main.Remove(property);
            extended.Add(property);
        }

        // The extended packet keeps the properties in the order they had.
        extended.Sort((a, b) => _properties.IndexOf(a).CompareTo(_properties.IndexOf(b)));
        byte[] rest = XmpWriter.Write(extended, _prefixes, wrapper: false);
        string guid = Md5.HashToHex(rest);
        note.Value = guid;
        return (XmpWriter.Write(main, _prefixes), rest, guid);
    }

    /// <summary>Removes the top-level properties a test picks out.</summary>
    internal XmpBuilder RemoveWhere(Predicate<XmpProperty> match)
    {
        _properties.RemoveAll(match);
        return this;
    }

    internal int Count => _properties.Count;

    private XmpProperty? Find(string namespaceUri, string name) =>
        _properties.Find(p => p.Name == name && p.Namespace == namespaceUri);

    private XmpBuilder Replace(XmpProperty property)
    {
        int at = _properties.FindIndex(p => p.Name == property.Name && p.Namespace == property.Namespace);
        if (at >= 0)
            _properties[at] = property;
        else
            _properties.Add(property);
        return this;
    }

    private XmpProperty New(string namespaceUri, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(namespaceUri);
        CheckName(name, nameof(name));
        return new XmpProperty(namespaceUri, PrefixFor(namespaceUri, null), name);
    }

    /// <summary>A deep copy, so that the builder's tree is its own, with the prefixes this builder writes.</summary>
    private XmpProperty Copy(XmpProperty source)
    {
        if (source.Namespace.Length == 0)
            throw new ArgumentException($"The property '{source.Name}' has no namespace; XMP names all have one.", nameof(source));
        CheckName(source.Name, nameof(source));

        var copy = new XmpProperty(source.Namespace, PrefixFor(source.Namespace, source.Prefix), source.Name)
        {
            Kind = source.Kind,
            Value = source.Value
        };
        foreach (var qualifier in source.Qualifiers)
            copy.AddQualifier(Copy(qualifier));
        foreach (var child in source.Children)
            copy.AddChild(Copy(child));
        return copy;
    }

    /// <summary>
    /// The prefix a namespace is written with: the one registered, else the one suggested if it
    /// is free and usable, else an invented one.
    /// </summary>
    private string PrefixFor(string namespaceUri, string? suggested)
    {
        if (_prefixes.TryGetValue(namespaceUri, out string? prefix))
            return prefix;

        if (string.IsNullOrEmpty(suggested) || !IsName(suggested) || _prefixes.ContainsValue(suggested))
        {
            int number = 1;
            do
            {
                suggested = string.Create(CultureInfo.InvariantCulture, $"ns{number++}");
            }
            while (_prefixes.ContainsValue(suggested));
        }

        _prefixes[namespaceUri] = suggested;
        return suggested;
    }

    private static void CheckName(string name, string parameter)
    {
        ArgumentException.ThrowIfNullOrEmpty(name, parameter);
        if (!IsName(name))
            throw new ArgumentException($"'{name}' is not a name XML allows: letters, digits, '.', '-' and '_', not starting with a digit, '.' or '-'.", parameter);
    }

    /// <summary>Whether text is an XML name without a colon, which is what a prefix and a local name must be.</summary>
    internal static bool IsName(string text)
    {
        if (text.Length == 0 || !(char.IsLetter(text[0]) || text[0] == '_'))
            return false;

        foreach (char c in text)
        {
            if (!(char.IsLetterOrDigit(c) || c is '.' or '-' or '_'))
                return false;
        }

        return true;
    }
}
