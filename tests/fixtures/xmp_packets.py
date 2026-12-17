"""XMP packets written by hand for the metadata fixtures (XMP specification Part 1, section 7).

One model of properties is written out in each spelling RDF/XML allows a packet, so every
spelling has to read back as the same properties, and what a reader must report is the model
flattened, never the output of the code under test.

A node is a dict: "q" (the qualified name, "dc:title"), then one of
  "value": text                       a simple value
  "fields": [nodes]                   a structure
  "items": [nodes], "kind": Bag|Seq|Alt   an array, whose items are nodes named "rdf:li"
and optionally "lang" (an xml:lang qualifier), "qualifiers": [nodes] and "resource": True (the
value is a URI, written as rdf:resource)."""
from xml.sax.saxutils import escape, quoteattr

NS = {
    "rdf": "http://www.w3.org/1999/02/22-rdf-syntax-ns#",
    "dc": "http://purl.org/dc/elements/1.1/",
    "xmp": "http://ns.adobe.com/xap/1.0/",
    "xmpRights": "http://ns.adobe.com/xap/1.0/rights/",
    "xmpMM": "http://ns.adobe.com/xap/1.0/mm/",
    "stRef": "http://ns.adobe.com/xap/1.0/sType/ResourceRef#",
    "exif": "http://ns.adobe.com/exif/1.0/",
    "xmpNote": "http://ns.adobe.com/xmp/note/",
    "test": "http://example.com/ns/test/1.0/",
}


def li(value, lang=None):
    node = {"q": "rdf:li", "value": value}
    if lang:
        node["lang"] = lang
    return node


MODEL = [
    {"q": "dc:title", "kind": "Alt", "items": [li("Harbour at dusk", "x-default"), li("Hafen bei Dämmerung", "de"),
                                                li("Harbour, late", "en-AU")]},
    {"q": "dc:creator", "kind": "Seq", "items": [li("Ada Example"), li("Bob Sample")]},
    {"q": "dc:subject", "kind": "Bag", "items": [li("harbour"), li("dusk"), li("boats & <ships>")]},
    {"q": "dc:rights", "kind": "Alt", "items": [li("© 2024 Example", "x-default")]},
    {"q": "xmp:CreateDate", "value": "2024-03-09T17:45:30.25+10:00"},
    {"q": "xmp:CreatorTool", "value": "FixtureGen 1.0"},
    {"q": "xmp:Rating", "value": "4"},
    {"q": "xmpRights:Marked", "value": "True"},
    {"q": "exif:Flash", "fields": [{"q": "exif:Fired", "value": "True"}, {"q": "exif:Mode", "value": "2"}]},
    {"q": "xmpMM:DerivedFrom", "fields": [{"q": "stRef:instanceID", "value": "xmp.iid:1234"},
                                         {"q": "stRef:documentID", "value": "xmp.did:5678"}]},
    {"q": "test:Link", "value": "http://example.com/original", "resource": True},
    {"q": "test:Note", "value": "Qualified", "qualifiers": [{"q": "test:role", "value": "caption"}]},
    {"q": "test:Nested", "fields": [
        {"q": "test:Sizes", "kind": "Seq", "items": [li("1"), li("2")]},
        {"q": "test:Inner", "fields": [{"q": "test:Deep", "value": "yes"}]},
    ]},
]


def is_plain(node):
    """A simple value with nothing attached, which RDF lets a writer spell as an attribute."""
    return "value" in node and not node.get("resource") and not node.get("qualifiers") and not node.get("lang")


def flatten(nodes, parent=None, parent_kind=None, out=None):
    """Every node in reading order: itself, its qualifiers (language first), then what it holds."""
    out = [] if out is None else out
    for index, node in enumerate(nodes, 1):
        if parent is None:
            path = node["q"]
        elif parent_kind == "Struct":
            path = f"{parent}/{node['q']}"
        else:
            path = f"{parent}[{index}]"

        kind = node.get("kind") or ("Struct" if "fields" in node else "Simple")
        out.append({"path": path, "kind": kind, "value": node.get("value")})
        if node.get("lang"):
            out.append({"path": f"{path}/@xml:lang", "kind": "Simple", "value": node["lang"]})
        for qualifier in node.get("qualifiers", []):
            out.append({"path": f"{path}/@{qualifier['q']}", "kind": "Simple", "value": qualifier["value"]})
        if kind != "Simple":
            flatten(node.get("fields") or node.get("items"), path, kind, out)
    return out


def _lang(node):
    return f' xml:lang={quoteattr(node["lang"])}' if node.get("lang") else ""


def element(node, compact, indent="   "):
    """One property element. Canonical: everything as elements. Compact: attributes wherever RDF allows."""
    q, pad = node["q"], indent
    if node.get("resource"):
        return f'{pad}<{q}{_lang(node)} rdf:resource={quoteattr(node["value"])}/>\n'

    if node.get("qualifiers"):
        if compact:
            attrs = "".join(f' {x["q"]}={quoteattr(x["value"])}' for x in node["qualifiers"])
            return f'{pad}<{q}{_lang(node)} rdf:value={quoteattr(node["value"])}{attrs}/>\n'
        inner = f'{pad} <rdf:value>{escape(node["value"])}</rdf:value>\n'
        inner += "".join(element(x, compact, pad + " ") for x in node["qualifiers"])
        return f'{pad}<{q}{_lang(node)} rdf:parseType="Resource">\n{inner}{pad}</{q}>\n'

    if "value" in node:
        return f'{pad}<{q}{_lang(node)}>{escape(node["value"])}</{q}>\n'

    if "fields" in node:
        fields = node["fields"]
        if compact and all(is_plain(f) for f in fields):
            attrs = "".join(f' {f["q"]}={quoteattr(f["value"])}' for f in fields)
            return f"{pad}<{q}{attrs}/>\n"
        inner = "".join(element(f, compact, pad + "  ") for f in fields)
        if compact:
            return f'{pad}<{q} rdf:parseType="Resource">\n{inner}{pad}</{q}>\n'
        return f"{pad}<{q}>\n{pad} <rdf:Description>\n{inner}{pad} </rdf:Description>\n{pad}</{q}>\n"

    items = "".join(element(i, compact, pad + "  ") for i in node["items"])
    return f'{pad}<{q}>\n{pad} <rdf:{node["kind"]}>\n{items}{pad} </rdf:{node["kind"]}>\n{pad}</{q}>\n'


def _namespaces(prefixes):
    return "".join(f'\n    xmlns:{p}="{NS[p]}"' for p in prefixes)


def packet(body, wrapper=True, padding=64):
    xml = f'<x:xmpmeta xmlns:x="adobe:ns:meta/" x:xmptk="FixtureGen">\n <rdf:RDF xmlns:rdf="{NS["rdf"]}">\n{body} </rdf:RDF>\n</x:xmpmeta>\n'
    if not wrapper:
        return xml
    return '<?xpacket begin="﻿" id="W5M0MpCehiHzreSzNTczkc9d"?>\n' + xml + " " * padding + '\n<?xpacket end="w"?>'


def canonical(model=MODEL, **kw):
    """One rdf:Description, every property an element, structures as nested rdf:Description."""
    prefixes = [p for p in NS if p != "rdf"]
    body = f'  <rdf:Description rdf:about=""{_namespaces(prefixes)}>\n'
    body += "".join(element(n, compact=False) for n in model)
    body += "  </rdf:Description>\n"
    return packet(body, **kw), flatten(model)


def compact(model=MODEL):
    """Two rdf:Description elements; plain values as their attributes, structures as attributes or
    parseType="Resource", a qualified value as rdf:value with attributes, and a comment thrown in.
    Attributes are read before child elements, so the plain values of each element come first."""
    half = len(model) // 2
    body, order = "", []
    for part in (model[:half], model[half:]):
        plain = [n for n in part if is_plain(n)]
        rest = [n for n in part if not is_plain(n)]
        attrs = "".join(f"\n    {n['q']}={quoteattr(n['value'])}" for n in plain)
        body += f'  <rdf:Description rdf:about=""{_namespaces([p for p in NS if p != "rdf"])}{attrs}>\n'
        body += "   <!-- written the short way -->\n"
        body += "".join(element(n, compact=True) for n in rest)
        body += "  </rdf:Description>\n"
        order += plain + rest
    return packet(body, wrapper=False), flatten(order)
