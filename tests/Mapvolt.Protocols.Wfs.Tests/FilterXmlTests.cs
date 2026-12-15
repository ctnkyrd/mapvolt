using System.Net;
using System.Net.Sockets;
using static Mapvolt.Protocols.Wfs.Tests.Filters;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Tests 13 and 14: namespaces, the forms of XML, names of properties, and what the reader never does.</summary>
public sealed class FilterXmlTests
{
    private const string Kind =
        "<PropertyIsEqualTo><ValueReference>kind</ValueReference><Literal>a</Literal></PropertyIsEqualTo>";
    private const string Box = "<lowerCorner>1 2</lowerCorner><upperCorner>3 4</upperCorner>";
    private const string GmlBox = "<gml:lowerCorner>1 2</gml:lowerCorner><gml:upperCorner>3 4</gml:upperCorner>";

    [Theory]
    [InlineData($"<Filter xmlns=\"{Fes}\">{Kind}</Filter>")]
    [InlineData(
        $"<f:Filter xmlns:f=\"{Fes}\"><f:PropertyIsEqualTo><f:ValueReference>kind</f:ValueReference><f:Literal>a</f:Literal></f:PropertyIsEqualTo></f:Filter>"
    )]
    [InlineData(
        $"<a:Filter xmlns:a=\"{Fes}\"><PropertyIsEqualTo xmlns=\"{Fes}\"><ValueReference>kind</ValueReference><b:Literal xmlns:b=\"{Fes}\">a</b:Literal></PropertyIsEqualTo></a:Filter>"
    )]
    [InlineData(
        $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><!-- c --><?pi x?>\n<Filter xmlns=\"{Fes}\"><!-- c --><?pi x?>{Kind}</Filter>"
    )]
    public void Any_prefix_or_the_default_namespace_counts(string xml) => Assert.Equal("Equal(kind, 'a')", Tree(xml));

    [Theory]
    [InlineData(
        $"<BBOX><g:Envelope xmlns:g=\"{Gml}\" srsName=\"EPSG:3857\"><g:lowerCorner>1 2</g:lowerCorner><g:upperCorner>3 4</g:upperCorner></g:Envelope></BBOX>"
    )]
    [InlineData($"<BBOX><Envelope xmlns=\"{Gml}\" srsName=\"EPSG:3857\">{Box}</Envelope></BBOX>")]
    public void An_Envelope_of_GML_3_2_with_any_prefix(string predicate) =>
        Assert.Equal("PlacedBox(EPSG:3857, 1 2 3 4)", Tree($"<Filter xmlns=\"{Fes}\">{predicate}</Filter>"));

    [Theory]
    [InlineData($"<Filter>{Kind}</Filter>")]
    [InlineData(
        "<ogc:Filter xmlns:ogc=\"http://www.opengis.net/ogc\"><ogc:PropertyIsNull><ogc:PropertyName>kind</ogc:PropertyName></ogc:PropertyIsNull></ogc:Filter>"
    )]
    [InlineData($"<fes:Filter xmlns:fes=\"http://www.opengis.net/ogc\">{Kind}</fes:Filter>")]
    [InlineData($"<Filter xmlns=\"http://www.opengis.net/fes/2.1\">{Kind}</Filter>")]
    [InlineData($"<Filter xmlns=\"{Gml}\">{Kind}</Filter>")]
    [InlineData("<x/>")]
    [InlineData(
        $"<PropertyIsEqualTo xmlns=\"{Fes}\"><ValueReference>kind</ValueReference><Literal>a</Literal></PropertyIsEqualTo>"
    )]
    public void Only_a_Filter_of_version_2_is_read(string xml) => AssertIs(Parsing, NotVersion2, Refused(xml));

    [Theory]
    [InlineData(
        "<fes:Filter><fes:PropertyIsNull><fes:ValueReference>kind</fes:ValueReference></fes:PropertyIsNull></fes:Filter>",
        "fes"
    )]
    [InlineData(
        $"<fes:Filter xmlns:fes=\"{Fes}\"><fes:BBOX><gml:Envelope srsName=\"EPSG:3857\">{GmlBox}</gml:Envelope></fes:BBOX></fes:Filter>",
        "gml"
    )]
    [InlineData(
        $"<Filter xmlns=\"{Fes}\"><PropertyIsEqualTo><ValueReference>kind</ValueReference><Literal xsi:type=\"string\">a</Literal></PropertyIsEqualTo></Filter>",
        "xsi"
    )]
    public void An_undeclared_prefix_is_named(string xml, string prefix) =>
        AssertIs(Parsing, Undeclared(prefix), Refused(xml));

    [Fact]
    public void Names_of_older_versions_are_explained()
    {
        AssertIs(
            Parsing,
            OldPropertyName,
            RefusedOf("<fes:PropertyIsNull><fes:PropertyName>kind</fes:PropertyName></fes:PropertyIsNull>")
        );
        var owslib = RecordedFilterTests.Recorded("owslib-filter-bbox").Replace("ows:BoundingBox", "geom");
        AssertIs(Parsing, Gml31, Refused(owslib));
        AssertIs(
            Parsing,
            Gml31,
            RefusedOf(
                $"<fes:BBOX><Envelope xmlns=\"http://www.opengis.net/gml\" srsName=\"EPSG:3857\">{Box}</Envelope></fes:BBOX>"
            )
        );
    }

    /// <summary>Nothing is guessed: a known local name in another namespace is not that element.</summary>
    [Theory]
    [InlineData(
        $"<g:PropertyIsNull xmlns:g=\"{Gml}\"><fes:ValueReference>kind</fes:ValueReference></g:PropertyIsNull>"
    )]
    [InlineData("<fes:PropertyIsNull><ValueReference>kind</ValueReference></fes:PropertyIsNull>")]
    [InlineData($"<fes:BBOX><fes:Envelope srsName=\"EPSG:3857\">{Box}</fes:Envelope></fes:BBOX>")]
    [InlineData($"<fes:BBOX><Envelope xmlns=\"urn:other\" srsName=\"EPSG:3857\">{Box}</Envelope></fes:BBOX>")]
    public void An_element_of_another_namespace_is_refused(string predicate) => RefusedOf(predicate);

    [Theory]
    [InlineData("ko<!-- x -->nut", "konut")]
    [InlineData("<![CDATA[a<b&c]]>", "a<b&c")]
    [InlineData("&amp;&lt;&gt;&quot;&apos;&#199;&#x130;", "&<>\"'Çİ")]
    [InlineData(" a  b ", " a  b ")]
    [InlineData("", "")]
    public void A_literal_is_its_text(string literal, string expected) =>
        Assert.Equal($"Equal(kind, '{expected}')", Of(Compare("PropertyIsEqualTo", "kind", literal)));

    [Fact]
    public void A_literal_with_an_element_inside_is_refused() =>
        RefusedOf(Compare("PropertyIsEqualTo", "kind", "<fes:Literal>a</fes:Literal>"));

    [Theory]
    [InlineData("kind", "kind")]
    [InlineData("mapvolt:kind", "kind")]
    [InlineData("m:kind", "kind")]
    [InlineData("İlçe_x0020_Sınırı", "İlçe Sınırı")]
    [InlineData("mapvolt:İlçe_x0020_Sınırı", "İlçe Sınırı")]
    [InlineData("İlçe Sınırı", "İlçe Sınırı")]
    public void Each_form_of_a_name_finds_the_column(string name, string column) =>
        Assert.Equal(
            $"IsNull({column})",
            Tree(
                $"<Filter xmlns=\"{Fes}\" xmlns:m=\"urn:mapvolt:features\"><PropertyIsNull><ValueReference>{name}</ValueReference></PropertyIsNull></Filter>"
            )
        );

    [Theory]
    [InlineData("owner")]
    [InlineData("Kind")]
    [InlineData("parcels/kind")]
    [InlineData("@gml:id")]
    [InlineData("gml:name")]
    public void Other_names_are_no_property(string name) =>
        AssertIs(Invalid, NoProperty("parcels", name), RefusedOf(Compare("PropertyIsEqualTo", name, "a")));

    [Theory]
    [InlineData("mapvolt:parcels/mapvolt:kind")]
    [InlineData("mapvolt:owner")]
    public void A_name_with_our_prefix_is_no_property_either(string name)
    {
        var error = RefusedOf(Compare("PropertyIsEqualTo", name, "a"));

        Assert.Equal(Invalid, error.Code);
        Assert.StartsWith("Layer parcels has no property '", error.Message);
    }

    /// <summary>FES 2.0 allows only elements between the elements of a condition.</summary>
    [Theory]
    [InlineData(
        "<fes:And>x<fes:PropertyIsNull><fes:ValueReference>kind</fes:ValueReference></fes:PropertyIsNull></fes:And>"
    )]
    [InlineData("<fes:PropertyIsNull><fes:ValueReference>kind</fes:ValueReference>&#160;</fes:PropertyIsNull>")]
    [InlineData(
        "<fes:Not><![CDATA[x]]><fes:PropertyIsNull><fes:ValueReference>kind</fes:ValueReference></fes:PropertyIsNull></fes:Not>"
    )]
    public void Text_between_elements_is_refused(string predicate) => Assert.Equal(Parsing, RefusedOf(predicate).Code);

    [Fact]
    public void Two_properties_are_named()
    {
        var error = RefusedOf(
            "<fes:PropertyIsEqualTo><fes:ValueReference>kind</fes:ValueReference><fes:ValueReference>ad</fes:ValueReference></fes:PropertyIsEqualTo>"
        );

        AssertIs(
            NotSupported,
            "FILTER compares two properties in PropertyIsEqualTo. Compare a property with a literal.",
            error
        );
    }

    /// <summary>The prefix counts by its namespace: mapvolt bound elsewhere is not ours, and the configured one is.</summary>
    [Fact]
    public void Only_the_namespace_of_the_features_makes_a_prefix_ours()
    {
        string Filter(string spaces, string name) =>
            $"<Filter xmlns=\"{Fes}\" {spaces}><PropertyIsNull><ValueReference>{name}</ValueReference></PropertyIsNull></Filter>";
        var type = FeatureTypes.Find(Document, "parcels")!;

        AssertIs(
            Invalid,
            NoProperty("parcels", "mapvolt:kind"),
            Refused(Filter("xmlns:mapvolt=\"urn:other\"", "mapvolt:kind"))
        );
        Assert.Equal(
            "IsNull(kind)",
            Text(FilterReader.Read(Filter("xmlns:c=\"urn:city\"", "c:kind"), type, null, new Projection(), "urn:city"))
        );
        var error = Assert.Throws<WfsException>(() =>
            FilterReader.Read(
                Filter("xmlns:m=\"urn:mapvolt:features\"", "m:kind"),
                type,
                null,
                new Projection(),
                "urn:city"
            )
        );
        Assert.Equal((Invalid, "filter"), (error.Code, error.Locator));
    }

    [Fact]
    public void The_geometry_cannot_be_compared() =>
        Assert.Equal(NotComparable("geom"), RefusedOf(Compare("PropertyIsEqualTo", "mapvolt:geom", "a")).Message);

    [Theory]
    [InlineData("abc", ": line 1, position 1.")]
    [InlineData($"<fes:Filter xmlns:fes=\"{Fes}\">\n<fes:Not>\n</fes:Filter>", ": line 3, position 3.")]
    [InlineData(
        $"<Filter xmlns=\"{Fes}\"><PropertyIsNull><ValueReference>kind</ValueReference></PropertyIsNull></Filter><x/>",
        null
    )]
    [InlineData(
        $"<Filter xmlns=\"{Fes}\"><PropertyIsEqualTo><ValueReference>kind</ValueReference><Literal>&nbsp;</Literal></PropertyIsEqualTo></Filter>",
        null
    )]
    [InlineData("", null)]
    [InlineData("<", null)]
    public void Broken_XML_is_refused_with_its_place(string xml, string? place)
    {
        var error = Refused(xml);

        Assert.Equal(Parsing, error.Code);
        Assert.StartsWith(NotWellFormed, error.Message);
        if (place is not null)
        {
            Assert.Equal(NotWellFormed + place, error.Message);
        }
    }

    /// <summary>The reader reaches neither a file nor the network: a listener on this machine sees no connection.</summary>
    [Fact]
    public void A_DOCTYPE_is_refused_without_opening_anything()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var web = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/x";
        var file = Path.Combine(Path.GetTempPath(), $"mapvolt-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, "secret-of-the-machine");
        try
        {
            var body =
                $"<Filter xmlns=\"{Fes}\"><PropertyIsEqualTo><ValueReference>kind</ValueReference><Literal>&x;</Literal></PropertyIsEqualTo></Filter>";
            string[] all =
            [
                $"<!DOCTYPE Filter [<!ENTITY x SYSTEM \"{new Uri(file)}\">]>{body}",
                $"<!DOCTYPE Filter [<!ENTITY x SYSTEM \"{web}\">]>{body}",
                $"<!DOCTYPE Filter SYSTEM \"{web}\">{body}",
                $"<!DOCTYPE Filter [<!ENTITY % p SYSTEM \"{web}\"> %p;]>{body}",
                $"<!DOCTYPE Filter [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;\"><!ENTITY x \"&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;\">]>{body}",
                $"<!DOCTYPE Filter>{body.Replace("&x;", "a")}",
            ];
            foreach (var xml in all)
            {
                AssertIs(Parsing, NotWellFormed + ".", Refused(xml));
            }
            Assert.Contains(
                "include",
                RefusedOf($"<xi:include xmlns:xi=\"http://www.w3.org/2001/XInclude\" href=\"{web}\"/>").Message
            );
            Assert.False(listener.Pending());
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>Foreign text reaches an error only through RequestText.Quote.</summary>
    [Fact]
    public void No_error_shows_more_than_40_characters_of_the_input()
    {
        var name = string.Concat(Enumerable.Range(0, 300).Select(i => (char)('a' + (i * 7 % 26))));
        string[] all =
        [
            Wrap(Compare("PropertyIsEqualTo", name, "a")),
            Wrap($"<fes:{name}/>"),
            $"<{name}/>",
            $"<{name}:Filter/>",
            $"<Filter xmlns=\"{Fes}\" {name}:x=\"1\"/>",
            Wrap($"<fes:BBOX><gml:Envelope srsName=\"{name}\">{GmlBox}</gml:Envelope></fes:BBOX>"),
            Wrap(Compare("PropertyIsEqualTo", "floors", name)),
            Wrap(
                Compare(
                    "PropertyIsLike",
                    "ad",
                    "a",
                    attributes: $" wildCard=\"{name}\" singleChar=\".\" escapeChar=\"!\""
                )
            ),
            Wrap(Compare("PropertyIsEqualTo", "kind", $"&{name};")),
            Wrap($"<{name}>"),
            Wrap($"<fes:BBOX><fes:ValueReference>{name}</fes:ValueReference></fes:BBOX>"),
        ];
        foreach (var xml in all)
        {
            var message = Refused(xml).Message;
            for (var i = 0; i + 41 <= name.Length; i++)
            {
                Assert.DoesNotContain(name.Substring(i, 41), message);
            }
        }
    }
}
