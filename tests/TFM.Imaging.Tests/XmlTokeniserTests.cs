using TFM.Imaging.Xmp;

namespace TFM.Imaging.Tests;

/// <summary>The XML reader under XMP: what it accepts, and what it refuses because a packet has no use for it.</summary>
public class XmlTokeniserTests
{
    [Fact]
    public void Elements_Attributes_AndText_ComeInOrder_WithNamespacesResolved()
    {
        var xml = new XmlTokeniser(
            "<?xml version='1.0'?><!-- c --><a:root xmlns:a='urn:a' xmlns='urn:d' a:x=\"1\" y='two'>" +
            "text<child/><a:b>more</a:b></a:root>  ");

        Assert.True(xml.Read());
        Assert.Equal((XmlTokenKind.StartElement, "urn:a", "a", "root"), (xml.Kind, xml.NamespaceUri, xml.Prefix, xml.LocalName));
        Assert.Equal(
            [new XmlAttribute("urn:a", "a", "x", "1"), new XmlAttribute("", "", "y", "two")],
            xml.Attributes);
        Assert.Equal(1, xml.Depth);

        Assert.True(xml.Read());
        Assert.Equal((XmlTokenKind.Text, "text"), (xml.Kind, xml.Text));

        // An empty element is a start and then an end; without a prefix it is in the default namespace.
        Assert.True(xml.Read());
        Assert.Equal((XmlTokenKind.StartElement, "urn:d", "child", 2), (xml.Kind, xml.NamespaceUri, xml.LocalName, xml.Depth));
        Assert.True(xml.Read());
        Assert.Equal((XmlTokenKind.EndElement, "child", 1), (xml.Kind, xml.LocalName, xml.Depth));

        Assert.True(xml.Read());
        Assert.Equal((XmlTokenKind.StartElement, "urn:a", "b"), (xml.Kind, xml.NamespaceUri, xml.LocalName));
        Assert.True(xml.Read());
        Assert.Equal("more", xml.Text);
        Assert.True(xml.Read());
        Assert.Equal((XmlTokenKind.EndElement, "b"), (xml.Kind, xml.LocalName));
        Assert.True(xml.Read());
        Assert.Equal((XmlTokenKind.EndElement, "root", 0), (xml.Kind, xml.LocalName, xml.Depth));

        Assert.False(xml.Read());
        Assert.False(xml.Failed);
    }

    [Fact]
    public void NamespaceDeclaration_EndsWithItsElement_AndAnInnerOneWins()
    {
        var xml = new XmlTokeniser("<r xmlns:p='urn:outer'><p:a xmlns:p='urn:inner'><p:b/></p:a><p:c/></r>");
        var seen = new List<string>();
        while (xml.Read())
        {
            if (xml.Kind == XmlTokenKind.StartElement)
                seen.Add($"{xml.LocalName}={xml.NamespaceUri}");
        }

        Assert.False(xml.Failed);
        Assert.Equal(["r=", "a=urn:inner", "b=urn:inner", "c=urn:outer"], seen);
    }

    [Fact]
    public void References_AreResolved_InTextAndAttributes()
    {
        var xml = new XmlTokeniser("<r a='&lt;&#65;&#x42;&quot;\t\n'>&amp;&gt;&apos;<![CDATA[&amp;<x>]]></r>");

        Assert.True(xml.Read());
        Assert.Equal("<AB\"  ", xml.Attributes[0].Value);
        Assert.True(xml.Read());
        Assert.Equal("&>'", xml.Text);
        Assert.True(xml.Read());
        Assert.Equal("&amp;<x>", xml.Text);
    }

    [Fact]
    public void SkipElement_PassesOverEverythingInside()
    {
        var xml = new XmlTokeniser("<r><skip a='1'><x><y/>t</x><![CDATA[z]]></skip><keep/></r>");
        Assert.True(xml.Read());
        Assert.True(xml.Read());
        Assert.Equal("skip", xml.LocalName);

        Assert.True(xml.SkipElement());
        Assert.True(xml.Read());

        Assert.Equal((XmlTokenKind.StartElement, "keep"), (xml.Kind, xml.LocalName));
    }

    [Theory]
    [InlineData("<!DOCTYPE r><r/>")]
    [InlineData("<r><!ENTITY x 'y'></r>")]
    [InlineData("<r>&undefined;</r>")]
    [InlineData("<r>&#0;</r>")]
    [InlineData("<r>&#xD800;</r>")]
    [InlineData("<r>&#x110000;</r>")]
    [InlineData("<r>&amp</r>")]
    [InlineData("<r a='&bad;'/>")]
    [InlineData("<r a='<'/>")]
    [InlineData("<r a=1/>")]
    [InlineData("<r a='1'b='2'/>")]
    [InlineData("<r a/>")]
    [InlineData("<r></s>")]
    [InlineData("<r>")]
    [InlineData("<r><a></r></a>")]
    [InlineData("</r>")]
    [InlineData("<p:r/>")]
    [InlineData("<r p:a='1'/>")]
    [InlineData("<:r/>")]
    [InlineData("<r)x/>")]
    [InlineData("<1r/>")]
    [InlineData("<r 1a='x'/>")]
    [InlineData("<r xmlns:p='urn:p' p:a)='x'/>")]
    [InlineData("<r xmlns:p='urn:p'><p:\uFFFDb/></r>")]
    [InlineData("<r:/>")]
    [InlineData("<r><!-- never closed</r>")]
    [InlineData("<r><![CDATA[never closed</r>")]
    [InlineData("<r><?pi never closed</r>")]
    [InlineData("<r")]
    [InlineData("<r a='unterminated/>")]
    [InlineData("<>")]
    public void MalformedOrDisallowed_Fails_WithoutThrowing(string document)
    {
        var xml = new XmlTokeniser(document);
        while (xml.Read())
        {
        }

        Assert.True(xml.Failed);
        Assert.False(xml.Read());
    }

    [Fact]
    public void NestingBeyondTheLimit_Fails()
    {
        var withinLimit = new XmlTokeniser(string.Concat(Enumerable.Repeat("<a>", 64)) + string.Concat(Enumerable.Repeat("</a>", 64)));
        var beyondLimit = new XmlTokeniser(string.Concat(Enumerable.Repeat("<a>", 65)) + string.Concat(Enumerable.Repeat("</a>", 65)));

        while (withinLimit.Read())
        {
        }

        while (beyondLimit.Read())
        {
        }

        Assert.False(withinLimit.Failed);
        Assert.True(beyondLimit.Failed);
    }

    [Fact]
    public void WhatLiesOutsideTheRoot_IsNotReported()
    {
        var xml = new XmlTokeniser("\uFEFF \n<?xpacket begin='' id='x'?>\n<r/>\n   \n<?xpacket end='w'?>");
        var kinds = new List<XmlTokenKind>();
        while (xml.Read())
            kinds.Add(xml.Kind);

        Assert.False(xml.Failed);
        Assert.Equal([XmlTokenKind.StartElement, XmlTokenKind.EndElement], kinds);
    }
}
