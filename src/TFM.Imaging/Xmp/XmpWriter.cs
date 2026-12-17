using System.Text;

namespace TFM.Imaging.Xmp;

/// <summary>
/// Writes an XMP packet in the canonical form of the XMP specification (Part 1, section 7.9.2):
/// the <c>xpacket</c> wrapper, <c>x:xmpmeta</c>, <c>rdf:RDF</c> and one <c>rdf:Description</c>
/// that declares every namespace used and holds every property as an element.
/// </summary>
/// <remarks>
/// A structure is written as <c>rdf:parseType="Resource"</c>, an array as <c>rdf:Bag</c>,
/// <c>rdf:Seq</c> or <c>rdf:Alt</c> of <c>rdf:li</c>, a language as <c>xml:lang</c>, and any
/// other qualifier as the general form: the value under <c>rdf:value</c> with the qualifiers
/// beside it. The packet is UTF-8 without padding: it is written whole each time, never edited
/// in place.
/// </remarks>
internal static class XmpWriter
{
    private const string PacketId = "W5M0MpCehiHzreSzNTczkc9d";

    /// <param name="properties">The top-level properties.</param>
    /// <param name="prefixes">The prefix of every namespace the properties use.</param>
    /// <param name="wrapper">
    /// Whether to write the <c>xpacket</c> wrapper. Extended XMP is stored without one.
    /// </param>
    public static byte[] Write(IReadOnlyList<XmpProperty> properties, IReadOnlyDictionary<string, string> prefixes, bool wrapper = true)
    {
        var used = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in properties)
            CollectNamespaces(property, prefixes, used);

        var xml = new StringBuilder(1024);
        if (wrapper)
            xml.Append("<?xpacket begin=\"\uFEFF\" id=\"").Append(PacketId).Append("\"?>\n");
        xml.Append("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">\n");
        xml.Append("<rdf:RDF xmlns:rdf=\"").Append(XmpNamespaces.Rdf).Append("\">\n");
        xml.Append("<rdf:Description rdf:about=\"\"");
        foreach (var (prefix, uri) in used)
        {
            xml.Append("\n xmlns:").Append(prefix).Append("=\"");
            AppendEscaped(xml, uri, attribute: true);
            xml.Append('"');
        }

        if (properties.Count == 0)
        {
            xml.Append("/>\n");
        }
        else
        {
            xml.Append(">\n");
            foreach (var property in properties)
                WriteProperty(xml, property, prefixes);
            xml.Append("</rdf:Description>\n");
        }

        xml.Append("</rdf:RDF>\n</x:xmpmeta>");
        if (wrapper)
            xml.Append("\n<?xpacket end=\"w\"?>");
        return Encoding.UTF8.GetBytes(xml.ToString());
    }

    /// <summary>The prefix and URI of every namespace a property, what it holds and its qualifiers use.</summary>
    private static void CollectNamespaces(XmpProperty property, IReadOnlyDictionary<string, string> prefixes, SortedDictionary<string, string> used)
    {
        // rdf is declared on rdf:RDF, and xml never needs declaring.
        if (property.Namespace is not (XmpNamespaces.Rdf or XmpNamespaces.Xml))
            used[prefixes[property.Namespace]] = property.Namespace;
        foreach (var qualifier in property.Qualifiers)
            CollectNamespaces(qualifier, prefixes, used);
        foreach (var child in property.Children)
            CollectNamespaces(child, prefixes, used);
    }

    private static void WriteProperty(StringBuilder xml, XmpProperty property, IReadOnlyDictionary<string, string> prefixes, bool withQualifiers = true)
    {
        string name = $"{prefixes[property.Namespace]}:{property.Name}";
        xml.Append('<').Append(name);

        bool general = false;
        if (withQualifiers)
        {
            foreach (var qualifier in property.Qualifiers)
            {
                if (qualifier.Namespace == XmpNamespaces.Xml && qualifier.Name == "lang")
                {
                    xml.Append(" xml:lang=\"");
                    AppendEscaped(xml, qualifier.Value ?? string.Empty, attribute: true);
                    xml.Append('"');
                }
                else
                {
                    general = true;
                }
            }
        }

        if (general)
        {
            // The general form of a qualified value: a resource whose rdf:value is the value.
            xml.Append(" rdf:parseType=\"Resource\">\n<rdf:value");
            WriteValue(xml, property, "rdf:value", prefixes);
            foreach (var qualifier in property.Qualifiers)
            {
                if (!(qualifier.Namespace == XmpNamespaces.Xml && qualifier.Name == "lang"))
                    WriteProperty(xml, qualifier, prefixes, withQualifiers: false);
            }

            xml.Append("</").Append(name).Append(">\n");
            return;
        }

        WriteValue(xml, property, name, prefixes);
    }

    /// <summary>What follows an element's name and attributes: its value and its end tag.</summary>
    private static void WriteValue(StringBuilder xml, XmpProperty property, string name, IReadOnlyDictionary<string, string> prefixes)
    {
        switch (property.Kind)
        {
            case XmpValueKind.Simple:
                if (string.IsNullOrEmpty(property.Value))
                {
                    xml.Append("/>\n");
                }
                else
                {
                    xml.Append('>');
                    AppendEscaped(xml, property.Value, attribute: false);
                    xml.Append("</").Append(name).Append(">\n");
                }

                break;

            case XmpValueKind.Struct:
                xml.Append(" rdf:parseType=\"Resource\">\n");
                foreach (var field in property.Children)
                    WriteProperty(xml, field, prefixes);
                xml.Append("</").Append(name).Append(">\n");
                break;

            default:
                string array = property.Kind switch
                {
                    XmpValueKind.Bag => "rdf:Bag",
                    XmpValueKind.Seq => "rdf:Seq",
                    _ => "rdf:Alt"
                };
                xml.Append(">\n<").Append(array).Append(">\n");
                foreach (var item in property.Children)
                    WriteProperty(xml, item, prefixes);
                xml.Append("</").Append(array).Append(">\n</").Append(name).Append(">\n");
                break;
        }
    }

    /// <summary>
    /// Text as XML character data or an attribute value. The characters XML cannot hold at all
    /// (most control characters, unpaired surrogates) are left out.
    /// </summary>
    private static void AppendEscaped(StringBuilder xml, string text, bool attribute)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            switch (c)
            {
                case '&': xml.Append("&amp;"); break;
                case '<': xml.Append("&lt;"); break;
                case '>': xml.Append("&gt;"); break;
                case '"' when attribute: xml.Append("&quot;"); break;
                case '\t' or '\n' or '\r' when attribute:
                    xml.Append("&#").Append((int)c).Append(';');
                    break;
                case '\r':
                    xml.Append("&#13;");
                    break;
                case < ' ' when c is not ('\t' or '\n'):
                case '\uFFFE' or '\uFFFF':
                    break;
                default:
                    if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                        xml.Append(c).Append(text[++i]);
                    else if (!char.IsSurrogate(c))
                        xml.Append(c);
                    break;
            }
        }
    }
}
