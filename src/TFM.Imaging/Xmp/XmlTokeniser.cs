using System.Globalization;
using System.Text;

namespace TFM.Imaging.Xmp;

internal enum XmlTokenKind
{
    None,
    StartElement,
    EndElement,
    Text
}

/// <summary>One attribute of the current element, its name resolved against the namespaces in scope.</summary>
/// <param name="NamespaceUri">The namespace; empty for an attribute without a prefix, which has none.</param>
/// <param name="Prefix">The prefix as written; empty without one.</param>
/// <param name="LocalName">The name after the prefix.</param>
/// <param name="Value">The value, with character and entity references resolved.</param>
internal readonly record struct XmlAttribute(string NamespaceUri, string Prefix, string LocalName, string Value);

/// <summary>
/// Reads the XML an XMP packet is written in, a token at a time: elements with their attributes
/// and namespaces, and text. It is the part of XML 1.0 and Namespaces in XML that a packet can
/// use, and no more.
/// </summary>
/// <remarks>
/// A packet comes from an untrusted file, so what XML allows and a packet has no use for is left
/// out on purpose: a document type declaration fails the read, which rules out entity definitions
/// and with them every expansion attack; only the five predefined entities and numeric character
/// references are resolved; nesting is limited. Comments and processing instructions (the
/// <c>xpacket</c> wrapper among them) are skipped. An empty element is reported as a start
/// followed by an end, so a reader handles one shape. Nothing throws: a malformed document makes
/// <see cref="Read"/> return <see langword="false"/> with <see cref="Failed"/> set.
/// </remarks>
internal sealed class XmlTokeniser(string xml)
{
    public const string XmlNamespace = "http://www.w3.org/XML/1998/namespace";

    /// <summary>Deeper than any packet nests; a document beyond it is refused, not followed.</summary>
    private const int MaxDepth = 64;

    private readonly List<(int Start, int Length)> _open = [];
    private readonly List<(string Prefix, string Uri)> _bindings = [("xml", XmlNamespace)];
    private readonly List<int> _bindingMarks = [];
    private readonly List<XmlAttribute> _attributes = [];
    private readonly List<(int NameStart, int NameLength, string Value)> _rawAttributes = [];
    private int _pos;
    private bool _pendingEnd;

    /// <summary>What <see cref="Read"/> last found.</summary>
    public XmlTokenKind Kind { get; private set; }

    /// <summary>The current element's namespace; empty when it has none.</summary>
    public string NamespaceUri { get; private set; } = string.Empty;

    /// <summary>The current element's prefix as written; empty without one.</summary>
    public string Prefix { get; private set; } = string.Empty;

    /// <summary>The current element's name after its prefix.</summary>
    public string LocalName { get; private set; } = string.Empty;

    /// <summary>The current text, references resolved. Text is not trimmed or joined: a run may come in several tokens.</summary>
    public string Text { get; private set; } = string.Empty;

    /// <summary>The current start element's attributes, namespace declarations left out.</summary>
    public IReadOnlyList<XmlAttribute> Attributes => _attributes;

    /// <summary>How many elements are open, the current start element included.</summary>
    public int Depth => _open.Count;

    /// <summary>Whether the document turned out not to be well formed, or to use what is not allowed.</summary>
    public bool Failed { get; private set; }

    /// <summary>Moves to the next token. Returns <see langword="false"/> at the end, or on failure.</summary>
    public bool Read()
    {
        if (Failed)
            return false;

        if (_pendingEnd)
        {
            _pendingEnd = false;
            CloseElement();
            Kind = XmlTokenKind.EndElement;
            return true;
        }

        while (true)
        {
            if (_pos >= xml.Length)
            {
                Kind = XmlTokenKind.None;
                return _open.Count == 0 ? false : Fail();
            }

            if (xml[_pos] != '<')
            {
                int end = xml.IndexOf('<', _pos);
                if (end < 0)
                    end = xml.Length;
                var raw = xml.AsSpan(_pos, end - _pos);
                _pos = end;

                // Outside the root there is only the white space packets are padded with.
                if (_open.Count == 0)
                    continue;

                if (Decode(raw) is not { } text)
                    return Fail();
                Text = text;
                Kind = XmlTokenKind.Text;
                return true;
            }

            var rest = xml.AsSpan(_pos);
            if (rest.StartsWith("<!--"))
            {
                if (!SkipPast("-->", 4))
                    return Fail();
            }
            else if (rest.StartsWith("<![CDATA["))
            {
                int end = xml.IndexOf("]]>", _pos + 9, StringComparison.Ordinal);
                if (end < 0)
                    return Fail();
                int start = _pos + 9;
                _pos = end + 3;
                if (_open.Count == 0)
                    continue;

                Text = xml[start..end];
                Kind = XmlTokenKind.Text;
                return true;
            }
            else if (rest.StartsWith("<?"))
            {
                if (!SkipPast("?>", 2))
                    return Fail();
            }
            else if (rest.StartsWith("<!"))
            {
                // A document type declaration, or a declaration that belongs inside one.
                return Fail();
            }
            else if (rest.StartsWith("</"))
            {
                return ReadEndTag() || Fail();
            }
            else
            {
                return ReadStartTag() || Fail();
            }
        }
    }

    /// <summary>
    /// From a start element, moves past its matching end, whatever lies between. Returns
    /// <see langword="false"/> on failure.
    /// </summary>
    public bool SkipElement()
    {
        int depth = Depth;
        while (Read())
        {
            if (Kind == XmlTokenKind.EndElement && Depth < depth)
                return true;
        }

        return false;
    }

    private bool Fail()
    {
        Failed = true;
        Kind = XmlTokenKind.None;
        return false;
    }

    private bool SkipPast(string terminator, int from)
    {
        int end = xml.IndexOf(terminator, _pos + from, StringComparison.Ordinal);
        if (end < 0)
            return false;
        _pos = end + terminator.Length;
        return true;
    }

    private bool ReadStartTag()
    {
        int at = _pos + 1;
        if (!ReadName(ref at, out int nameStart, out int nameLength))
            return false;

        _rawAttributes.Clear();
        bool empty = false;
        while (true)
        {
            int beforeSpace = at;
            SkipWhiteSpace(ref at);
            if (at >= xml.Length)
                return false;

            if (xml[at] == '>')
            {
                at++;
                break;
            }

            if (xml[at] == '/')
            {
                if (at + 1 >= xml.Length || xml[at + 1] != '>')
                    return false;
                at += 2;
                empty = true;
                break;
            }

            // An attribute must be separated from what precedes it.
            if (at == beforeSpace || !ReadName(ref at, out int attributeStart, out int attributeLength))
                return false;

            SkipWhiteSpace(ref at);
            if (at >= xml.Length || xml[at] != '=')
                return false;
            at++;
            SkipWhiteSpace(ref at);
            if (at >= xml.Length || xml[at] is not ('"' or '\''))
                return false;

            char quote = xml[at++];
            int valueEnd = xml.IndexOf(quote, at);
            if (valueEnd < 0)
                return false;

            var rawValue = xml.AsSpan(at, valueEnd - at);
            if (rawValue.Contains('<') || Decode(rawValue, attribute: true) is not { } value)
                return false;

            _rawAttributes.Add((attributeStart, attributeLength, value));
            at = valueEnd + 1;
        }

        if (_open.Count >= MaxDepth)
            return false;

        _pos = at;
        _open.Add((nameStart, nameLength));
        _bindingMarks.Add(_bindings.Count);

        // Declarations first: they are in scope for the element that carries them and its attributes.
        foreach (var (start, length, value) in _rawAttributes)
        {
            var name = xml.AsSpan(start, length);
            if (name.SequenceEqual("xmlns"))
                _bindings.Add((string.Empty, value));
            else if (name.StartsWith("xmlns:") && name.Length > 6 && value.Length > 0)
                _bindings.Add((name[6..].ToString(), value));
        }

        _attributes.Clear();
        foreach (var (start, length, value) in _rawAttributes)
        {
            var name = xml.AsSpan(start, length);
            if (name.SequenceEqual("xmlns") || name.StartsWith("xmlns:"))
                continue;

            int colon = name.IndexOf(':');
            if (colon < 0)
            {
                if (!IsName(name))
                    return false;
                _attributes.Add(new XmlAttribute(string.Empty, string.Empty, name.ToString(), value));
                continue;
            }

            var prefix = name[..colon];
            if (!IsName(prefix) || !IsName(name[(colon + 1)..]) || Resolve(prefix) is not { } uri)
                return false;
            _attributes.Add(new XmlAttribute(uri, prefix.ToString(), name[(colon + 1)..].ToString(), value));
        }

        if (!SetElementName(xml.AsSpan(nameStart, nameLength)))
            return false;

        Kind = XmlTokenKind.StartElement;
        _pendingEnd = empty;
        return true;
    }

    private bool ReadEndTag()
    {
        int at = _pos + 2;
        if (!ReadName(ref at, out int nameStart, out int nameLength))
            return false;
        SkipWhiteSpace(ref at);
        if (at >= xml.Length || xml[at] != '>' || _open.Count == 0)
            return false;

        var name = xml.AsSpan(nameStart, nameLength);
        var (openStart, openLength) = _open[^1];
        if (!name.SequenceEqual(xml.AsSpan(openStart, openLength)) || !SetElementName(name))
            return false;

        _pos = at + 1;
        CloseElement();
        Kind = XmlTokenKind.EndElement;
        return true;
    }

    /// <summary>Closes the innermost element, and with it the namespaces it declared.</summary>
    private void CloseElement()
    {
        _open.RemoveAt(_open.Count - 1);
        int mark = _bindingMarks[^1];
        _bindingMarks.RemoveAt(_bindingMarks.Count - 1);
        _bindings.RemoveRange(mark, _bindings.Count - mark);
    }

    private bool SetElementName(ReadOnlySpan<char> name)
    {
        int colon = name.IndexOf(':');
        var prefix = colon < 0 ? default : name[..colon];
        if ((colon >= 0 && !IsName(prefix)) || !IsName(name[(colon + 1)..]))
            return false;

        // An element without a prefix is in the default namespace, if one is declared.
        string? uri = Resolve(prefix);
        if (uri is null && colon >= 0)
            return false;

        NamespaceUri = uri ?? string.Empty;
        Prefix = prefix.ToString();
        LocalName = name[(colon + 1)..].ToString();
        return true;
    }

    /// <summary>The namespace a prefix is bound to by the innermost declaration in scope.</summary>
    private string? Resolve(ReadOnlySpan<char> prefix)
    {
        for (int i = _bindings.Count - 1; i >= 0; i--)
        {
            if (prefix.SequenceEqual(_bindings[i].Prefix))
                return _bindings[i].Uri;
        }

        return null;
    }

    /// <summary>
    /// Whether text is a name without a colon: a prefix, or the part after one. Letters, digits,
    /// '.', '-' and '_', starting with a letter or '_'. That is narrower than XML's own rule, and
    /// is the one the writer holds names to, so that whatever is read can be written again.
    /// </summary>
    public static bool IsName(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty || !(char.IsLetter(text[0]) || text[0] == '_'))
            return false;

        foreach (char c in text)
        {
            if (!(char.IsLetterOrDigit(c) || c is '.' or '-' or '_'))
                return false;
        }

        return true;
    }

    private bool ReadName(ref int at, out int start, out int length)
    {
        start = at;
        while (at < xml.Length && xml[at] is not (' ' or '\t' or '\r' or '\n' or '=' or '/' or '>' or '<' or '"' or '\'' or '&'))
            at++;
        length = at - start;
        return length > 0;
    }

    private void SkipWhiteSpace(ref int at)
    {
        while (at < xml.Length && xml[at] is ' ' or '\t' or '\r' or '\n')
            at++;
    }

    /// <summary>
    /// Resolves the references in character data or an attribute value: the five predefined
    /// entities and numeric character references. Any other entity would need a definition, and
    /// definitions are not accepted, so it fails. In an attribute value, white space characters
    /// become spaces, as XML normalises them.
    /// </summary>
    private static string? Decode(ReadOnlySpan<char> raw, bool attribute = false)
    {
        if (!raw.Contains('&') && !(attribute && raw.ContainsAny('\t', '\r', '\n')))
            return raw.ToString();

        var builder = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c != '&')
            {
                builder.Append(attribute && c is '\t' or '\r' or '\n' ? ' ' : c);
                continue;
            }

            int end = raw[i..].IndexOf(';');
            if (end < 2)
                return null;

            var reference = raw.Slice(i + 1, end - 1);
            i += end;
            if (reference[0] == '#')
            {
                bool hex = reference.Length > 1 && reference[1] is 'x';
                var digits = reference[(hex ? 2 : 1)..];
                if (digits.IsEmpty || digits.Length > 8 ||
                    !int.TryParse(digits, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out int code) ||
                    code is 0 or > 0x10FFFF or (>= 0xD800 and <= 0xDFFF))
                {
                    return null;
                }

                builder.Append(char.ConvertFromUtf32(code));
                continue;
            }

            switch (reference)
            {
                case "lt": builder.Append('<'); break;
                case "gt": builder.Append('>'); break;
                case "amp": builder.Append('&'); break;
                case "quot": builder.Append('"'); break;
                case "apos": builder.Append('\''); break;
                default: return null;
            }
        }

        return builder.ToString();
    }
}
