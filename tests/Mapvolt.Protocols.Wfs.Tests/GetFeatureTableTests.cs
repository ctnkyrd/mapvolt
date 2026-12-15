using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Filters;
using static Mapvolt.Protocols.Wfs.Tests.GetFeatureReaderTests;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Steps 7 and 8 of GetFeature: what needs the table, and the first mistake in the order of the design.</summary>
public sealed class GetFeatureTableTests
{
    private static readonly AttributeColumn _id = new("id", AttributeType.Int32);
    private static readonly AttributeColumn _name = new("name", AttributeType.Text);

    /// <summary>A column that the client may not see, one that the server cannot read, and one that is not there.</summary>
    public static readonly TheoryData<string> Hiding = ["hidden", "unreadable", "missing"];

    private static GetFeature Read(string query, Snapshot? snapshot = null) =>
        GetFeatureReaderTests.Read(query, snapshot);

    private static WfsException Refused(string query, Snapshot? snapshot = null) =>
        GetFeatureReaderTests.Refused(query, snapshot);

    internal static Snapshot Owner(string hiding) =>
        Snapshot(
            null,
            hiding switch
            {
                "hidden" => Layer("parcels", Mercator)
                    .Table([_id, new("owner", AttributeType.Text), _name], properties: ["id", "name"]),
                "unreadable" => Layer("parcels", Mercator).Table([_id, _name], properties: ["id", "owner", "name"]),
                _ => Layer("parcels", Mercator).Table([_id, _name]),
            }
        );

    /// <summary>Without a CRS the numbers are in the CRS of the table, in the order of EPSG, whatever SRSNAME says.</summary>
    [Theory]
    [InlineData("parcels", "1,2,3,4", "", "EPSG:3857", "1 2 3 4")]
    [InlineData("parcels", "1,2,1,2", "", "EPSG:3857", "1 2 1 2")] // a point
    [InlineData(
        "parcels",
        "-1.7e308,-1.7e308,1.7e308,1.7e308",
        "",
        "EPSG:3857",
        "-1.7E+308 -1.7E+308 1.7E+308 1.7E+308"
    )]
    [InlineData("parcels", "1,2,3,4,urn:ogc:def:crs:EPSG::3857", "", "EPSG:3857", "1 2 3 4")]
    [InlineData("parcels", "1,2,3,4,urn:ogc:def:crs:EPSG::4326", "", "EPSG:4326", "2 1 4 3")]
    [InlineData("parcels", "1,2,3,4,EPSG:4326", "", "EPSG:4326", "1 2 3 4")]
    [InlineData("parcels", "1,2,3,4,CRS:84", "", "CRS:84", "1 2 3 4")]
    [InlineData("places", "1,2,3,4", "", "EPSG:4326", "2 1 4 3")]
    [InlineData("places", "1,2,3,4", "&SRSNAME=CRS:84", "EPSG:4326", "2 1 4 3")]
    [InlineData("places", "1,2,3,4", "&SRSNAME=EPSG:3857", "EPSG:4326", "2 1 4 3")]
    public void A_box_is_kept_east_first_in_its_own_CRS(
        string layer,
        string box,
        string more,
        string crs,
        string numbers
    )
    {
        var request = Read($"{Base}&TYPENAMES={layer}&BBOX={box}{more}");

        Assert.Equal($"PlacedBox({crs}, {numbers})", Text(request.Box!));
    }

    [Fact]
    public void A_layer_that_is_away_is_503_after_every_mistake_that_needs_no_table()
    {
        var away = Document.Without(["parcels"]);

        Assert.Equal(ErrorKind.SourceUnavailable, Assert.Throws<MapvoltException>(() => Read(Parcels, away)).Kind);
        AssertRefused(WfsException.InvalidParameterValue, "count", Parcels + "&COUNT=x", away);
        AssertRefused(WfsException.InvalidParameterValue, "outputformat", Parcels + "&OUTPUTFORMAT=x", away);
        AssertRefused(WfsException.InvalidParameterValue, "resulttype", Parcels + "&RESULTTYPE=x", away);
        AssertRefused(WfsException.InvalidParameterValue, "startindex", Parcels + "&STARTINDEX=x", away);
        AssertRefused(WfsException.InvalidParameterValue, "bbox", Parcels + "&BBOX=3,2,1,4", away);
        AssertRefused(WfsException.OptionNotSupported, "filter", Parcels + "&BBOX=1,2,3,4&FILTER=x", away);
    }

    /// <summary>What needs the columns or the CRS of the table cannot be known while it is away.</summary>
    [Theory]
    [InlineData("&SRSNAME=EPSG:9999")]
    [InlineData("&PROPERTYNAME=owner")]
    [InlineData("&BBOX=1,2,3,4,EPSG:9999")]
    [InlineData("&FILTER=%3Cx")]
    [InlineData("&FILTER=%3Cfes:Filter%20xmlns:fes%3D%22http://www.opengis.net/fes/2.0%22/%3E")]
    public void What_needs_the_table_is_503_while_it_is_away(string more)
    {
        var error = Assert.Throws<MapvoltException>(() => Read(Parcels + more, Document.Without(["parcels"])));

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
    }

    /// <summary>Test 26: each pair of neighbours. The later mistake stands first in the query.</summary>
    [Theory]
    [InlineData(Base + "&OUTPUTFORMAT=x&TYPENAMES=nothing", "typenames")]
    [InlineData(Parcels + "&RESULTTYPE=x&OUTPUTFORMAT=x", "outputformat")]
    [InlineData(Parcels + "&COUNT=x&RESULTTYPE=x", "resulttype")]
    [InlineData(Parcels + "&STARTINDEX=x&COUNT=x", "count")]
    [InlineData(Parcels + "&FILTER=x&BBOX=1,2,3,4&STARTINDEX=x", "startindex")]
    [InlineData(Parcels + "&BBOX=3,2,1,4&FILTER=x", "filter")]
    [InlineData(Parcels + "&SRSNAME=EPSG:9999&BBOX=3,2,1,4", "bbox")]
    [InlineData(Parcels + "&PROPERTYNAME=owner&SRSNAME=EPSG:9999", "srsName")]
    [InlineData(Parcels + "&BBOX=1,2,3,4,EPSG:9999&PROPERTYNAME=owner", "propertyname")]
    [InlineData(Parcels + "&FILTER=%3Cx&PROPERTYNAME=owner", "propertyname")]
    [InlineData(Parcels + "&FILTER=%3Cx&COUNT=x", "count")]
    [InlineData(Parcels + "&RESULTTYPE=hits&COUNT=x", "count")] // hits check every parameter
    [InlineData(Parcels + "&RESULTTYPE=hits&PROPERTYNAME=owner", "propertyname")]
    public void The_first_mistake_in_the_order_of_the_design_is_reported(string query, string locator) =>
        Assert.Equal(locator, Refused(query).Locator);

    /// <summary>The name stays as the client wrote it; the answer repeats it.</summary>
    [Theory]
    [InlineData("urn:ogc:def:crs:EPSG::3857", "EPSG:3857", false)]
    [InlineData("http://www.opengis.net/def/crs/EPSG/0/3857", "EPSG:3857", false)]
    [InlineData("EPSG:3857", "EPSG:3857", false)]
    [InlineData("http://www.opengis.net/gml/srs/epsg.xml#3857", "EPSG:3857", false)]
    [InlineData("urn:ogc:def:crs:EPSG::4326", "EPSG:4326", true)]
    [InlineData("http://www.opengis.net/def/crs/EPSG/0/4326", "EPSG:4326", true)]
    [InlineData("EPSG:4326", "EPSG:4326", false)]
    [InlineData("urn:ogc:def:crs:OGC:1.3:CRS84", "CRS:84", false)]
    [InlineData("http://www.opengis.net/def/crs/OGC/1.3/CRS84", "CRS:84", false)]
    [InlineData("OGC:CRS84", "CRS:84", false)]
    [InlineData("CRS:84", "CRS:84", false)]
    public void Each_form_of_srsname_is_read(string name, string id, bool northFirst)
    {
        foreach (var format in new[] { "", "&OUTPUTFORMAT=json" })
        {
            var crs = Read($"{Parcels}&SRSNAME={Uri.EscapeDataString(name)}{format}").Crs;

            Assert.Equal((name, id, northFirst), (crs.Name, crs.Crs.Id, crs.NorthFirst));
        }
    }

    [Theory]
    [InlineData("epsg:3857")]
    [InlineData("EPSG:5254")]
    [InlineData("EPSG:03857")]
    [InlineData("urn:ogc:def:crs:EPSG:3857")]
    [InlineData("EPSG:3857%20")]
    public void Another_srsname_is_refused(string name) =>
        AssertRefused(WfsException.InvalidParameterValue, "srsName", Parcels + "&SRSNAME=" + name);

    /// <summary>The order is that of the schema; the client only chooses.</summary>
    [Theory]
    [InlineData("kind,id", "id,kind", false)]
    [InlineData("kind,id,kind", "id,kind", false)]
    [InlineData("(kind,id)", "id,kind", false)]
    [InlineData("mapvolt:kind,geom", "kind", true)]
    [InlineData("mapvolt:geom,mapvolt:id", "id", true)]
    [InlineData("geom", "", true)]
    [InlineData("*", All, true)]
    [InlineData("(*)", All, true)]
    [InlineData("", All, true)]
    [InlineData("%C4%B0l%C3%A7e_x0020_S%C4%B1n%C4%B1r%C4%B1", "İlçe Sınırı", false)]
    public void Propertyname_chooses_columns(string value, string names, bool hasGeometry)
    {
        var request = Read(Parcels + "&PROPERTYNAME=" + value);

        Assert.Equal((names, hasGeometry), (Names(request), request.HasGeometry));
    }

    [Theory]
    [InlineData(",kind")]
    [InlineData("kind,")]
    [InlineData("kind,,id")]
    [InlineData("()")]
    [InlineData("*,kind")]
    [InlineData("(kind)(id)")]
    [InlineData("((kind))")]
    [InlineData("(kind")]
    [InlineData("Kind")]
    [InlineData("nothing")]
    [InlineData("parcels/kind")]
    [InlineData("gml:name")]
    public void Other_property_names_do_not_exist(string value)
    {
        var error = Refused(Parcels + "&PROPERTYNAME=" + value);

        Assert.Equal((WfsException.InvalidParameterValue, "propertyname"), (error.Code, error.Locator));
        Assert.StartsWith("Layer parcels has no property '", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Test 21 without HTTP: the same words wherever the name stands.</summary>
    [Theory]
    [MemberData(nameof(Hiding))]
    public void A_hidden_column_is_a_column_that_does_not_exist(string hiding)
    {
        foreach (
            var (more, locator) in new[]
            {
                ("&PROPERTYNAME=owner", "propertyname"),
                ("&FILTER=" + Escaped(Wrap(Compare("PropertyIsEqualTo", "owner", "x"))), "filter"),
                (
                    "&FILTER="
                        + Escaped(
                            Wrap(
                                "<fes:PropertyIsNull><fes:ValueReference>owner</fes:ValueReference></fes:PropertyIsNull>"
                            )
                        ),
                    "filter"
                ),
                (
                    "&FILTER="
                        + Escaped(
                            Wrap(
                                Compare(
                                    "PropertyIsLike",
                                    "owner",
                                    "a*",
                                    attributes: " wildCard=\"*\" singleChar=\".\" escapeChar=\"!\""
                                )
                            )
                        ),
                    "filter"
                ),
            }
        )
        {
            var error = Refused(Parcels + more, Owner(hiding));

            Assert.Equal(
                (WfsException.InvalidParameterValue, locator, NoProperty("parcels", "owner")),
                (error.Code, error.Locator, error.Message)
            );
        }
    }

    [Fact]
    public void Filter_is_read_into_a_tree()
    {
        var request = Read(Parcels + "&FILTER=" + Escaped(Wrap(Compare("PropertyIsEqualTo", "kind", "konut"))));

        Assert.Equal("Equal(kind, 'konut')", Text(request.Filter!));
        AssertRefused(Parsing, "filter", Parcels + "&FILTER=%3Cx");
    }

    /// <summary>The reader of the filter learns SRSNAME, so an Envelope without srsName has a clear meaning or none.</summary>
    [Fact]
    public void An_envelope_without_srsname_follows_srsname()
    {
        var box = Escaped(
            Wrap(
                "<fes:BBOX><gml:Envelope><gml:lowerCorner>1 2</gml:lowerCorner><gml:upperCorner>3 4</gml:upperCorner></gml:Envelope></fes:BBOX>"
            )
        );

        Assert.Equal("PlacedBox(EPSG:3857, 1 2 3 4)", Text(Read(Parcels + "&FILTER=" + box).Filter!));
        var error = Refused(Parcels + "&SRSNAME=EPSG:4326&FILTER=" + box);
        Assert.Equal(("filter", NoSrsName("parcels", "EPSG:4326")), (error.Locator, error.Message));
    }

    /// <summary>The namespace of the document, not the one of the sample.</summary>
    [Fact]
    public void Filter_names_columns_in_the_configured_namespace()
    {
        var city = Document with { Server = Server(featureNamespace: "urn:city") };
        string Filter(string space) =>
            Escaped(
                $"<fes:Filter xmlns:fes=\"{Fes}\" xmlns:c=\"{space}\">"
                    + "<fes:PropertyIsEqualTo><fes:ValueReference>c:kind</fes:ValueReference>"
                    + "<fes:Literal>konut</fes:Literal></fes:PropertyIsEqualTo></fes:Filter>"
            );

        Assert.Equal("Equal(kind, 'konut')", Text(Read(Parcels + "&FILTER=" + Filter("urn:city"), city).Filter!));
        var error = Refused(Parcels + "&FILTER=" + Filter(FeatureTypes.DefaultNamespace), city);
        Assert.Equal(NoProperty("parcels", "c:kind"), error.Message);
    }
}
