using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Filters;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Steps 5 and 6 of GetFeature: what a request asks for, as far as it needs no table.</summary>
public sealed class GetFeatureReaderTests
{
    internal const string Base = "SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature";
    internal const string Parcels = Base + "&TYPENAMES=mapvolt:parcels";
    internal const string All = "id,ad,kind,floors,area,price,code,built,updated,İlçe Sınırı";

    internal static GetFeature Read(string query, Snapshot? snapshot = null)
    {
        var parameters = WfsParameters.Read("?" + query);
        parameters.Check();
        return new GetFeatureReader(new Filters.Projection()).Read(parameters, snapshot ?? Document);
    }

    internal static WfsException Refused(string query, Snapshot? snapshot = null) =>
        Assert.Throws<WfsException>(() => Read(query, snapshot));

    internal static void AssertRefused(string code, string locator, string query, Snapshot? snapshot = null)
    {
        var error = Refused(query, snapshot);
        Assert.Equal((code, locator, 400), (error.Code, error.Locator, error.Status));
    }

    private static Snapshot PageFeatures(int count) => Document with { Server = Server(pageFeatures: count) };

    internal static string Names(GetFeature request) => string.Join(",", request.Columns.Select(column => column.Name));

    internal static string Escaped(string filter) => Uri.EscapeDataString(filter);

    [Fact]
    public void A_layer_alone_asks_for_a_whole_page_of_gml()
    {
        var request = Read(Parcels);

        Assert.Equal("parcels", request.Type.Definition.Name);
        Assert.Equal(All, Names(request));
        Assert.True(request.HasGeometry);
        Assert.Equal(new AnswerCrs(Mercator, "urn:ogc:def:crs:EPSG::3857", false), request.Crs);
        Assert.Null(request.Box);
        Assert.Null(request.Filter);
        Assert.Equal(
            (10_000, 0L, false, false, false),
            (request.Count, request.StartIndex, request.HasPaging, request.IsJson, request.IsHits)
        );
    }

    [Fact]
    public void GeoJson_without_srsname_is_in_CRS_84()
    {
        var request = Read(Parcels + "&OUTPUTFORMAT=application/json");

        Assert.True(request.IsJson);
        Assert.Equal(("CRS:84", false), (request.Crs.Crs.Id, request.Crs.NorthFirst));
    }

    /// <summary>Step 3: different values of one parameter. The locator is the name in lower case, but srsName.</summary>
    [Theory]
    [InlineData("&SRSNAME=EPSG:3857&srsName=EPSG:4326", "srsName")]
    [InlineData("&COUNT=1&count=2", "count")]
    [InlineData("&PROPERTYNAME=id&PropertyName=kind", "propertyname")]
    [InlineData("&FILTER=a&filter=b", "filter")]
    public void A_parameter_with_two_values_is_refused(string more, string locator)
    {
        var parameters = WfsParameters.Read("?" + Parcels + more);

        var error = Assert.Throws<WfsException>(parameters.Check);
        Assert.Equal((WfsException.InvalidParameterValue, locator), (error.Code, error.Locator));
    }

    [Fact]
    public void Typenames_must_name_one_layer_that_exists()
    {
        AssertRefused(WfsException.MissingParameterValue, "typenames", Base);
        AssertRefused(WfsException.MissingParameterValue, "typenames", Base + "&TYPENAMES=");
        AssertRefused(WfsException.OptionNotSupported, "typenames", Base + "&TYPENAMES=mapvolt:parcels,mapvolt:places");
        AssertRefused(WfsException.InvalidParameterValue, "typenames", Base + "&TYPENAMES=nothing", Full());
        // A layer for WMS only is not there for WFS, in the same words.
        Assert.Equal(
            Refused(Base + "&TYPENAMES=nothing", Full()).Message.Replace("nothing", "rivers", StringComparison.Ordinal),
            Refused(Base + "&TYPENAMES=rivers", Full()).Message
        );
    }

    /// <summary>As the query arrives: a plus sign is a space, %2B a plus sign.</summary>
    [Theory]
    [InlineData("application/gml%2Bxml;%20version=3.2", false)]
    [InlineData("application/gml+xml;+version=3.2", false)]
    [InlineData("application/gml%2Bxml;version=3.2", false)]
    [InlineData("APPLICATION/GML%2BXML;%20VERSION=3.2", false)]
    [InlineData("text/xml;%20subtype=gml/3.2", false)]
    [InlineData("text/xml;+subtype%3Dgml%2F3.2", false)]
    [InlineData("gml32", false)]
    [InlineData("GML32", false)]
    [InlineData("", false)]
    [InlineData("application/geo%2Bjson", true)]
    [InlineData("application/geo+json", true)]
    [InlineData("application/json", true)]
    [InlineData("json", true)]
    [InlineData("geojson", true)]
    [InlineData("GeoJSON", true)]
    public void Each_name_of_a_format_is_read(string format, bool isJson) =>
        Assert.Equal(isJson, Read(Parcels + "&OUTPUTFORMAT=" + format).IsJson);

    [Theory]
    [InlineData("application/xml")]
    [InlineData("text/xml")]
    [InlineData("gml3")]
    [InlineData("application/vnd.geo%2Bjson")]
    [InlineData("csv")]
    public void Another_format_is_refused(string format) =>
        AssertRefused(WfsException.InvalidParameterValue, "outputformat", Parcels + "&OUTPUTFORMAT=" + format);

    [Theory]
    [InlineData("results", false)]
    [InlineData("Results", false)]
    [InlineData("", false)]
    [InlineData("hits", true)]
    [InlineData("HITS", true)]
    public void Resulttype_is_results_or_hits(string value, bool isHits) =>
        Assert.Equal(isHits, Read(Parcels + "&RESULTTYPE=" + value).IsHits);

    [Theory]
    [InlineData("hit")]
    [InlineData("count")]
    [InlineData("index")]
    public void Another_resulttype_is_refused(string value) =>
        AssertRefused(WfsException.InvalidParameterValue, "resulttype", Parcels + "&RESULTTYPE=" + value);

    [Theory]
    [InlineData("0", 0)]
    [InlineData("5", 5)]
    [InlineData("007", 7)]
    [InlineData("100000", 100_000)]
    public void Count_is_read(string value, int count)
    {
        var request = Read(Parcels + "&COUNT=" + value);

        Assert.Equal((count, true), (request.Count, request.HasPaging));
    }

    [Fact]
    public void An_empty_count_is_the_size_of_a_page() =>
        Assert.Equal((10_000, false), (Read(Parcels + "&COUNT=").Count, Read(Parcels + "&COUNT=").HasPaging));

    /// <summary>Digits only, and never cut to the highest.</summary>
    [Theory]
    [InlineData("100001")]
    [InlineData("-1")]
    [InlineData("%2B5")]
    [InlineData("+5")]
    [InlineData("5%20")]
    [InlineData("1.0")]
    [InlineData("1e3")]
    [InlineData("0x10")]
    [InlineData("%D9%A3")] // ARABIC-INDIC DIGIT THREE
    [InlineData("99999999999999999999")]
    public void Another_count_is_refused(string value) =>
        AssertRefused(WfsException.InvalidParameterValue, "count", Parcels + "&COUNT=" + value);

    [Fact]
    public void The_highest_count_is_the_larger_of_100000_and_the_page_size()
    {
        Assert.Equal(250_000, Read(Parcels + "&COUNT=250000", PageFeatures(250_000)).Count);
        AssertRefused(WfsException.InvalidParameterValue, "count", Parcels + "&COUNT=250001", PageFeatures(250_000));
        Assert.Equal(100_000, Read(Parcels + "&COUNT=100000", PageFeatures(50)).Count);
        Assert.Equal(50, Read(Parcels, PageFeatures(50)).Count);
        var error = Refused(Parcels + "&COUNT=100001");
        Assert.Matches("100[,.]?000", error.Message); // every limit stands in its error
    }

    [Theory]
    [InlineData("&STARTINDEX=0", 0L)]
    [InlineData("&STARTINDEX=12", 12L)]
    [InlineData("&STARTINDEX=9223372036854775807&COUNT=0", long.MaxValue)]
    [InlineData("&STARTINDEX=9223372036854775802&COUNT=5", long.MaxValue - 5)]
    public void Startindex_is_read(string more, long start)
    {
        var request = Read(Parcels + more);

        Assert.Equal((start, true), (request.StartIndex, request.HasPaging));
    }

    /// <summary>The next page starts at STARTINDEX + COUNT, so that must be a number too.</summary>
    [Theory]
    [InlineData("&STARTINDEX=9223372036854775808")]
    [InlineData("&STARTINDEX=9223372036854775807&COUNT=1")]
    [InlineData("&STARTINDEX=-1")]
    [InlineData("&STARTINDEX=%2B1")]
    [InlineData("&STARTINDEX=1.0")]
    [InlineData("&STARTINDEX=1e3")]
    public void Another_startindex_is_refused(string more) =>
        AssertRefused(WfsException.InvalidParameterValue, "startindex", Parcels + more);

    [Fact]
    public void Filter_and_bbox_together_are_refused()
    {
        var filter = Escaped(Wrap(Compare("PropertyIsEqualTo", "kind", "konut")));

        var error = Refused(Parcels + "&BBOX=1,2,3,4&FILTER=" + filter);

        Assert.Equal(
            (
                WfsException.OptionNotSupported,
                "filter",
                "Send FILTER or BBOX, not both. A box can stand in the filter."
            ),
            (error.Code, error.Locator, error.Message)
        );
    }

    [Theory]
    [InlineData("3,2,1,4")]
    [InlineData("1,4,3,2")]
    [InlineData("1,2,3")]
    [InlineData("1,2,3,4,5,6")]
    [InlineData("1,,3,4")]
    [InlineData("NaN,2,3,4")]
    [InlineData("1,2,Infinity,4")]
    [InlineData("-Infinity,2,3,4")]
    [InlineData("1,2,1e999,4")]
    [InlineData("1,2,1.8e308,4")] // above double.MaxValue, so infinity
    [InlineData("1,2,3,x")]
    [InlineData("1,2,3,4,EPSG:5254")] // not offered for this layer
    [InlineData("1,2,3,4,epsg:3857")]
    public void A_wrong_box_is_refused(string box) =>
        AssertRefused(WfsException.InvalidParameterValue, "bbox", Parcels + "&BBOX=" + box);

    [Fact]
    public void A_box_across_180_degrees_is_refused_with_the_advice_to_send_two()
    {
        var error = Refused(Parcels + "&BBOX=170,-10,-170,10,CRS:84");

        Assert.Equal((WfsException.InvalidParameterValue, "bbox"), (error.Code, error.Locator));
        Assert.Contains("two", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
