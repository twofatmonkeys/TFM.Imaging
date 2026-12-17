using System.Text;

namespace TFM.Imaging.Xmp;

/// <summary>
/// Reads the properties out of an XMP packet: the subset of RDF/XML that the XMP specification
/// (Part 1, section 7.9; ISO 16684-1) lets a packet use, in each of its equivalent spellings.
/// </summary>
/// <remarks>
/// The spellings: a property as an element or, when its value is simple, as an attribute of
/// <c>rdf:Description</c>; a structure as a nested <c>rdf:Description</c>, as
/// <c>rdf:parseType="Resource"</c>, or as attributes of an empty element; an array as
/// <c>rdf:Bag</c>, <c>rdf:Seq</c> or <c>rdf:Alt</c> with <c>rdf:li</c> items; a URI value as
/// <c>rdf:resource</c>; qualifiers as <c>xml:lang</c> or as the fields beside an
/// <c>rdf:value</c>. Forms RDF has and XMP forbids (other parse types) are passed over, along
/// with the element that uses them. The number of properties is limited, as nesting is by the
/// tokeniser.
/// </remarks>
internal sealed class XmpReader
{
    private const string Rdf = XmpNamespaces.Rdf;

    /// <summary>More properties, fields, items and qualifiers together than any packet has.</summary>
    private const int MaxNodes = 100_000;

    private readonly XmlTokeniser _xml;
    private int _nodes;

    private XmpReader(string packet) => _xml = new XmlTokeniser(packet);

    /// <summary>
    /// Adds the packet's top-level properties to <paramref name="properties"/>. Returns
    /// <see langword="false"/> when the packet is not well formed, has no <c>rdf:RDF</c> element,
    /// or is over a limit; what was read until then is not to be used.
    /// </summary>
    public static bool TryRead(string packet, List<XmpProperty> properties)
    {
        var reader = new XmpReader(packet);
        var top = new XmpProperty(string.Empty, string.Empty, string.Empty) { Kind = XmpValueKind.Struct };
        if (!reader.ReadDocument(top))
            return false;

        // The top-level properties have no parent: their paths start at their own names.
        foreach (var property in top.Children)
            properties.Add(Detach(property));
        return true;
    }

    private static XmpProperty Detach(XmpProperty property)
    {
        var copy = new XmpProperty(property.Namespace, property.Prefix, property.Name);
        copy.TakeValueOf(property);
        return copy;
    }

    private bool ReadDocument(XmpProperty top)
    {
        // rdf:RDF is the root, or sits inside x:xmpmeta; anything before it is wrapping.
        while (_xml.Read())
        {
            if (_xml.Kind == XmlTokenKind.StartElement && _xml.LocalName == "RDF" && _xml.NamespaceUri == Rdf)
                return ReadRdf(top) && Finish();
        }

        return false;
    }

    /// <summary>Reads to the end of the document, so that what follows rdf:RDF is checked too.</summary>
    private bool Finish()
    {
        while (_xml.Read())
        {
        }

        return !_xml.Failed;
    }

    private bool ReadRdf(XmpProperty top)
    {
        while (_xml.Read())
        {
            switch (_xml.Kind)
            {
                case XmlTokenKind.EndElement:
                    return true;
                case XmlTokenKind.StartElement:
                    if (!ReadNode(top))
                        return false;
                    break;
            }
        }

        return false;
    }

    /// <summary>
    /// A node element, <c>rdf:Description</c> or a typed node, from its start to its end: its
    /// property attributes and property elements become children of <paramref name="owner"/>.
    /// </summary>
    private bool ReadNode(XmpProperty owner)
    {
        foreach (var attribute in _xml.Attributes)
        {
            // rdf:about, rdf:ID and the like name the node; xml:lang on a node qualifies nothing.
            if (attribute.NamespaceUri is Rdf or XmlTokeniser.XmlNamespace || attribute.NamespaceUri.Length == 0)
                continue;
            if (!Add(owner, Simple(attribute)))
                return false;
        }

        while (_xml.Read())
        {
            switch (_xml.Kind)
            {
                case XmlTokenKind.EndElement:
                    return true;
                case XmlTokenKind.StartElement:
                    if (!ReadProperty(owner))
                        return false;
                    break;
            }
        }

        return false;
    }

    /// <summary>A property element, from its start to its end, added to <paramref name="owner"/>.</summary>
    private bool ReadProperty(XmpProperty owner)
    {
        // Every XMP name is in a namespace; an element without one is not XMP, and could not be
        // written back.
        if (_xml.NamespaceUri.Length == 0)
            return false;

        var property = new XmpProperty(_xml.NamespaceUri, _xml.Prefix, _xml.LocalName);
        string? resource = null, valueAttribute = null, parseType = null;
        List<XmpProperty>? fields = null;

        foreach (var attribute in _xml.Attributes)
        {
            if (attribute.NamespaceUri == XmlTokeniser.XmlNamespace)
            {
                if (attribute.LocalName == "lang")
                    property.AddQualifier(Simple(attribute));
            }
            else if (attribute.NamespaceUri == Rdf)
            {
                switch (attribute.LocalName)
                {
                    case "resource": resource = attribute.Value; break;
                    case "value": valueAttribute = attribute.Value; break;
                    case "parseType": parseType = attribute.Value; break;
                }
            }
            else if (attribute.NamespaceUri.Length > 0)
            {
                (fields ??= []).Add(Simple(attribute));
            }
        }

        if (parseType is not null)
        {
            // XMP allows only Resource: the element's children are the fields of a structure.
            if (parseType != "Resource")
                return _xml.SkipElement();

            property.Kind = XmpValueKind.Struct;
            if (!ReadFields(property))
                return false;
            LiftValue(property);
            return Add(owner, property);
        }

        StringBuilder? text = null;
        bool hasNode = false;
        while (true)
        {
            if (!_xml.Read())
                return false;
            if (_xml.Kind == XmlTokenKind.EndElement)
                break;

            if (_xml.Kind == XmlTokenKind.Text)
            {
                (text ??= new StringBuilder()).Append(_xml.Text);
            }
            else if (hasNode)
            {
                // A property holds one value; a second node is not XMP and is passed over.
                if (!_xml.SkipElement())
                    return false;
            }
            else
            {
                hasNode = true;
                if (!ReadValueNode(property))
                    return false;
            }
        }

        if (!hasNode)
        {
            if (valueAttribute is not null || resource is not null)
            {
                // The value is in the attribute, and the other attributes qualify it.
                property.Value = valueAttribute ?? resource;
                foreach (var field in fields ?? [])
                    property.AddQualifier(field);
            }
            else if (fields is not null)
            {
                property.Kind = XmpValueKind.Struct;
                foreach (var field in fields)
                    property.AddChild(field);
            }
            else
            {
                property.Value = text?.ToString() ?? string.Empty;
            }
        }

        return Add(owner, property);
    }

    /// <summary>The element inside a property element: an array, or a node that is a structure.</summary>
    private bool ReadValueNode(XmpProperty property)
    {
        if (_xml.NamespaceUri == Rdf && _xml.LocalName is "Bag" or "Seq" or "Alt")
        {
            property.Kind = _xml.LocalName switch
            {
                "Bag" => XmpValueKind.Bag,
                "Seq" => XmpValueKind.Seq,
                _ => XmpValueKind.Alt
            };

            while (_xml.Read())
            {
                switch (_xml.Kind)
                {
                    case XmlTokenKind.EndElement:
                        return true;
                    case XmlTokenKind.StartElement:
                        bool isItem = _xml.NamespaceUri == Rdf && _xml.LocalName == "li";
                        if (!(isItem ? ReadProperty(property) : _xml.SkipElement()))
                            return false;
                        break;
                }
            }

            return false;
        }

        property.Kind = XmpValueKind.Struct;
        if (!ReadNode(property))
            return false;
        LiftValue(property);
        return true;
    }

    /// <summary>The property elements of a <c>parseType="Resource"</c> element, to its end.</summary>
    private bool ReadFields(XmpProperty property)
    {
        while (_xml.Read())
        {
            switch (_xml.Kind)
            {
                case XmlTokenKind.EndElement:
                    return true;
                case XmlTokenKind.StartElement:
                    if (!ReadProperty(property))
                        return false;
                    break;
            }
        }

        return false;
    }

    /// <summary>
    /// A structure with an <c>rdf:value</c> field is not a structure: it is that field's value,
    /// and the other fields are its qualifiers.
    /// </summary>
    private static void LiftValue(XmpProperty property)
    {
        XmpProperty? value = null;
        foreach (var field in property.Children)
        {
            if (field.Name == "value" && field.Namespace == Rdf)
            {
                value = field;
                break;
            }
        }

        if (value is null)
            return;

        var others = property.Children.Where(f => !ReferenceEquals(f, value)).ToList();
        property.TakeValueOf(value);
        foreach (var other in others)
            property.AddQualifier(Detach(other));
    }

    private bool Add(XmpProperty owner, XmpProperty property)
    {
        if (++_nodes > MaxNodes)
            return false;
        owner.AddChild(property);
        return true;
    }

    private static XmpProperty Simple(XmlAttribute attribute) =>
        new(attribute.NamespaceUri, attribute.Prefix, attribute.LocalName) { Value = attribute.Value };
}
