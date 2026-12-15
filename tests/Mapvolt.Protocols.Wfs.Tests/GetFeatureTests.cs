using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Mapvolt.Core;
using Microsoft.Extensions.Logging;
using static Mapvolt.Protocols.Wfs.Tests.FeatureServer;
using static Mapvolt.Protocols.Wfs.Tests.Filters;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>GetFeature over HTTP with a source without a database: pages, hits, links and the errors of a source.</summary>
public sealed class GetFeatureTests
{
    private const string GeoJson = "application/geo+json";
    private const string S11 =
        "Layer parcels has more than 3 features here, and a GeoJSON map would not show that some are missing. Ask for a smaller BBOX, or send COUNT and read on with STARTINDEX.";

    private static string? Attribute(XElement page, string name) => page.Attribute(name)?.Value;

    private static Box? BoxOf(LayerQuery query) => query.Box ?? (query.Filter as InBox)?.Box;

    private static Snapshot PageFeatures(int count) => Document with { Server = Server(pageFeatures: count) };

    [Fact]
    public async Task A_page_of_gml_links_the_next_page_and_its_schema()
    {
        await using var server = Start();

        var page = await PageAsync(server, Get + "&COUNT=2");

        Assert.Equal(("2", "unknown"), (Attribute(page, "numberReturned"), Attribute(page, "numberMatched")));
        Assert.Equal($"{WfsAddress}{Get}&COUNT=2&STARTINDEX=2", Attribute(page, "next"));
        Assert.Null(Attribute(page, "previous"));
        Assert.Contains(
            $"urn:mapvolt:features {WfsAddress}SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType&TYPENAMES=mapvolt:parcels ",
            page.Attribute(XNamespace.Get("http://www.w3.org/2001/XMLSchema-instance") + "schemaLocation")!.Value,
            StringComparison.Ordinal
        );
        var query = Assert.Single(server.Source.Queries);
        Assert.Equal((QueryPurpose.Features, 0L), (query.Purpose, query.Page!.StartIndex));
    }

    [Fact]
    public async Task A_page_of_geojson_has_its_link_and_its_type()
    {
        await using var server = Start();

        var page = JsonDocument
            .Parse(await AnswerAsync(server, Get + "&COUNT=2&OUTPUTFORMAT=json", GeoJson))
            .RootElement;

        Assert.Equal(2, page.GetProperty("numberReturned").GetInt32());
        Assert.Equal(
            $"{WfsAddress}{Get}&OUTPUTFORMAT=json&COUNT=2&STARTINDEX=2",
            page.GetProperty("links")[0].GetProperty("href").GetString()
        );
        Assert.Equal(2, page.GetProperty("features").GetArrayLength());
    }

    /// <summary>The same work and headers, Content-Length too, and no body.</summary>
    [Fact]
    public async Task Head_does_the_same_work_without_a_body()
    {
        await using var server = Start();
        var body = await AnswerAsync(server, Get + "&COUNT=2");

        using var head = await server.SendAsync(HttpMethod.Head, Get + "&COUNT=2");

        Assert.Equal(200, (int)head.StatusCode);
        Assert.Equal(Encoding.UTF8.GetByteCount(body), head.Content.Headers.ContentLength);
        Assert.Equal("no-store", head.Headers.CacheControl?.ToString());
        Assert.Empty(await head.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, server.Source.Queries.Count);
        await TestServer.UntilAsync(() => server.Finished == 2, "the end of both requests");
        server.AssertIdle();
    }

    /// <summary>COUNT, STARTINDEX and SRSNAME do not change the number; next leads to the first page.</summary>
    [Theory]
    [InlineData("", "COUNT=10000&STARTINDEX=0")]
    [InlineData("&COUNT=1&STARTINDEX=2&SRSNAME=EPSG:4326", "SRSNAME=EPSG:4326&COUNT=1&STARTINDEX=2")]
    public async Task Hits_count_every_feature(string more, string first)
    {
        await using var server = Start();

        var hits = await PageAsync(server, $"{Get}&RESULTTYPE=hits{more}");
        var json = JsonDocument.Parse(
            await AnswerAsync(server, $"{Get}&RESULTTYPE=hits&OUTPUTFORMAT=geojson{more}", GeoJson)
        );

        Assert.Equal(("3", "0"), (Attribute(hits, "numberMatched"), Attribute(hits, "numberReturned")));
        Assert.Equal($"{WfsAddress}{Get}&{first}", Attribute(hits, "next"));
        Assert.Equal(3, json.RootElement.GetProperty("numberMatched").GetInt64());
        Assert.All(server.Source.Queries, query => Assert.Equal(QueryPurpose.Count, query.Purpose));
    }

    /// <summary>Test 28, S11: a GeoJSON map without COUNT and STARTINDEX must not miss features in silence.</summary>
    [Fact]
    public async Task Geojson_without_paging_is_refused_beyond_one_page()
    {
        await using var server = Start(PageFeatures(3), rows: 3);
        await AnswerAsync(server, Get + "&OUTPUTFORMAT=application/geo%2Bjson", GeoJson);

        server.Source.Rows = FakeFeatures.Numbered(4);

        Assert.Equal(
            new OwsError("InvalidParameterValue", "count", S11),
            await server.GetErrorAsync(Get + "&OUTPUTFORMAT=application/geo%2Bjson")
        );
        await AnswerAsync(server, Get + "&OUTPUTFORMAT=application/geo%2Bjson&COUNT=3", GeoJson);
        await AnswerAsync(server, Get + "&OUTPUTFORMAT=application/geo%2Bjson&STARTINDEX=0", GeoJson);
        await AnswerAsync(server, Get + "&OUTPUTFORMAT=application/geo%2Bjson&RESULTTYPE=hits", GeoJson);
        Assert.Equal($"{WfsAddress}{Get}&COUNT=3&STARTINDEX=3", Attribute(await PageAsync(server, Get), "next"));
        await TestServer.UntilAsync(() => server.Finished == 6, "the end of all requests");
        server.AssertIdle();
    }

    /// <summary>Test 28.</summary>
    [Theory]
    [InlineData("&COUNT=0", "0", null)]
    [InlineData("&STARTINDEX=10", "0", $"{WfsAddress}{Get}&COUNT=10&STARTINDEX=0")]
    [InlineData("&COUNT=100000", "3", null)]
    [InlineData("&COUNT=2&STARTINDEX=2", "1", $"{WfsAddress}{Get}&COUNT=2&STARTINDEX=0")]
    public async Task Edges_of_a_page_are_answered(string more, string returned, string? previous)
    {
        await using var server = Start();

        var page = await PageAsync(server, Get + more);

        Assert.Equal(
            (returned, null, previous),
            (Attribute(page, "numberReturned"), Attribute(page, "next"), Attribute(page, "previous"))
        );
    }

    [Theory]
    [InlineData("&COUNT=100001", "count")]
    [InlineData("&COUNT=-1", "count")]
    [InlineData("&COUNT=%2B5", "count")]
    [InlineData("&COUNT=1.0", "count")]
    [InlineData("&COUNT=1e3", "count")]
    [InlineData("&STARTINDEX=9223372036854775808", "startindex")]
    public async Task Wrong_numbers_are_refused_before_the_source(string more, string locator)
    {
        await using var server = Start();

        Assert.Equal(locator, (await server.GetErrorAsync(Get + more)).Locator);
        Assert.Empty(server.Source.Queries);
    }

    /// <summary>Test 30: the address of next, sent again, gives the next page.</summary>
    [Fact]
    public async Task Next_can_be_followed()
    {
        await using var server = Start(rows: 3);
        var filter = "FILTER=" + Uri.EscapeDataString(Wrap(Compare("PropertyIsNotEqualTo", "ad", "a&amp;b")));
        Assert.Contains("%26", filter, StringComparison.Ordinal);
        var query =
            $"count=1&{filter}&typeNames=mapvolt:parcels&key=abc&service=WFS&request=GetFeature&foo=1&version=2.0.0";
        var kept = $"{filter}&typeNames=mapvolt:parcels&service=WFS&request=GetFeature&foo=1&version=2.0.0";

        var next = Attribute(await PageAsync(server, query), "next");
        Assert.Equal($"{WfsAddress}{kept}&COUNT=1&STARTINDEX=1", next);
        var second = await PageAsync(server, next![WfsAddress.Length..]);

        Assert.Equal($"{WfsAddress}{kept}&COUNT=1&STARTINDEX=2", Attribute(second, "next"));
        Assert.Equal($"{WfsAddress}{kept}&COUNT=1&STARTINDEX=0", Attribute(second, "previous"));
        Assert.Equal(1L, server.Source.Queries.Last().Page!.StartIndex);
        Assert.Equal("NotEqual(ad, 'a&b')", Text(server.Source.Queries.Last().Filter!));
    }

    /// <summary>A box of another CRS is moved into that of the table; one of the table stays as it is, however large.</summary>
    [Theory]
    [InlineData("&BBOX=1,2,3,4,CRS:84", 1000, 2000, 3000, 4000)]
    [InlineData("&BBOX=1,2,3,4,urn:ogc:def:crs:EPSG::4326", 2000, 1000, 4000, 3000)]
    [InlineData("&BBOX=1,2,3,4", 1, 2, 3, 4)]
    [InlineData("&BBOX=-1.7e308,-1.7e308,1.7e308,1.7e308", -1.7e308, -1.7e308, 1.7e308, 1.7e308)]
    public async Task A_box_reaches_the_source_in_the_units_of_the_table(
        string more,
        double minX,
        double minY,
        double maxX,
        double maxY
    )
    {
        await using var server = Start();

        await AnswerAsync(server, Get + more);
        await AnswerAsync(server, Get + more + "&RESULTTYPE=hits");

        Assert.All(server.Source.Queries, query => Assert.Equal(new Box(minX, minY, maxX, maxY), BoxOf(query)));
    }

    /// <summary>Nothing is left of a box outside the area of its CRS: no row meets it, also under Not.</summary>
    [Theory]
    [InlineData("&BBOX=200,0,210,10,CRS:84", "Or()")]
    [InlineData("&FILTER=" + Outside, "Or()")]
    [InlineData("&FILTER=" + NotOutside, "Not(Or())")]
    public async Task A_box_with_nothing_left_meets_no_row(string more, string filter)
    {
        await using var server = Start();

        await AnswerAsync(server, Get + more);
        await AnswerAsync(server, Get + more + "&RESULTTYPE=hits");

        Assert.All(server.Source.Queries, query => Assert.Equal(filter, Text(query.Filter!)));
    }

    private const string Outside =
        "%3Cfes:Filter%20xmlns:fes=%22http://www.opengis.net/fes/2.0%22%20xmlns:gml=%22http://www.opengis.net/gml/3.2%22%3E"
        + Envelope
        + "%3C/fes:Filter%3E";
    private const string NotOutside =
        "%3Cfes:Filter%20xmlns:fes=%22http://www.opengis.net/fes/2.0%22%20xmlns:gml=%22http://www.opengis.net/gml/3.2%22%3E%3Cfes:Not%3E"
        + Envelope
        + "%3C/fes:Not%3E%3C/fes:Filter%3E";
    private const string Envelope =
        "%3Cfes:BBOX%3E%3Cgml:Envelope%20srsName=%22CRS:84%22%3E%3Cgml:lowerCorner%3E200%200%3C/gml:lowerCorner%3E"
        + "%3Cgml:upperCorner%3E210%2010%3C/gml:upperCorner%3E%3C/gml:Envelope%3E%3C/fes:BBOX%3E";

    /// <summary>Test 29: the requests of GDAL 3.13.3 and QGIS 3.44.16 as recorded, on the layers of the recording.</summary>
    [Theory]
    [InlineData(
        "gdal313-select",
        "SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:parcels&STARTINDEX=0&COUNT=5&PROPERTYNAME=ad,kind,geom",
        ""
    )]
    [InlineData(
        "gdal313-count",
        "SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:parcels&RESULTTYPE=hits",
        ""
    )]
    [InlineData(
        "gdal313-sql-count",
        "SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:parcels&RESULTTYPE=hits&PROPERTYNAME=id,ad,kind,floors,area,price,code,built,updated,%C4%B0l%C3%A7e_x0020_S%C4%B1n%C4%B1r%C4%B1",
        ""
    )]
    [InlineData(
        "gdal313-where-spat",
        "SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:parcels&STARTINDEX=5&COUNT=5&FILTER=%3CFilter%20xmlns%3D%22http:%2F%2Fwww.opengis.net%2Ffes%2F2.0%22%20xmlns:mapvolt%3D%22urn:mapvolt:features%22%20xmlns:gml%3D%22http:%2F%2Fwww.opengis.net%2Fgml%2F3.2%22%3E%3CAnd%3E%3CPropertyIsEqualTo%3E%3CValueReference%3Ekind%3C%2FValueReference%3E%3CLiteral%3Ekonut%3C%2FLiteral%3E%3C%2FPropertyIsEqualTo%3E%3CBBOX%3E%3CValueReference%3Emapvolt:geom%3C%2FValueReference%3E%3Cgml:Envelope%3E%3Cgml:lowerCorner%3E3224000.0000000000000000%205012000.0000000000000000%3C%2Fgml:lowerCorner%3E%3Cgml:upperCorner%3E3225000.0000000000000000%205013000.0000000000000000%3C%2Fgml:upperCorner%3E%3C%2Fgml:Envelope%3E%3C%2FBBOX%3E%3C%2FAnd%3E%3C%2FFilter%3E",
        "AllOf(Equal(kind, 'konut'), InBox(3224000 5012000 3225000 5013000))"
    )]
    [InlineData(
        "qgis-add-layer",
        "SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=mapvolt:parcels&STARTINDEX=0&COUNT=5&SRSNAME=urn:ogc:def:crs:EPSG::3857&BBOX=3223900,5011805.5555555559694767,3225500,5012694.4444444440305233,urn:ogc:def:crs:EPSG::3857&NAMESPACES=xmlns(mapvolt,urn:mapvolt:features)",
        "3223900 5011805.5555555559694767 3225500 5012694.4444444440305233"
    )]
    [InlineData(
        "qgis-add-layer-places",
        "SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=mapvolt:places&STARTINDEX=0&COUNT=5&SRSNAME=urn:ogc:def:crs:EPSG::4326&BBOX=40.58888888888888857,28.80000000000000071,41.31111111111111001,30.10000000000000142,urn:ogc:def:crs:EPSG::4326&NAMESPACES=xmlns(mapvolt,urn:mapvolt:features)",
        "28.80000000000000071 40.58888888888888857 30.10000000000000142 41.31111111111111001"
    )]
    [InlineData(
        "qgis-subset-date-box",
        "SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=mapvolt:parcels&STARTINDEX=5&COUNT=5&SRSNAME=urn:ogc:def:crs:EPSG::3857&FILTER=%3Cfes:Filter%20xmlns:gml%3D%22http://www.opengis.net/gml/3.2%22%20xmlns:fes%3D%22http://www.opengis.net/fes/2.0%22%20xmlns:mapvolt%3D%22urn:mapvolt:features%22%3E%0A%20%3Cfes:And%3E%0A%20%20%3Cfes:BBOX%3E%0A%20%20%20%3Cfes:ValueReference%3Emapvolt:geom%3C/fes:ValueReference%3E%0A%20%20%20%3Cgml:Envelope%20srsName%3D%22urn:ogc:def:crs:EPSG::3857%22%3E%0A%20%20%20%20%3Cgml:lowerCorner%3E3223820%205011900%3C/gml:lowerCorner%3E%0A%20%20%20%20%3Cgml:upperCorner%3E3224540%205012300%3C/gml:upperCorner%3E%0A%20%20%20%3C/gml:Envelope%3E%0A%20%20%3C/fes:BBOX%3E%0A%20%20%3Cfes:PropertyIsGreaterThanOrEqualTo%20xmlns:fes%3D%22http://www.opengis.net/fes/2.0%22%3E%0A%20%20%20%3Cfes:ValueReference%3Emapvolt:built%3C/fes:ValueReference%3E%0A%20%20%20%3Cfes:Literal%20xmlns:fes%3D%22http://www.opengis.net/fes/2.0%22%3E2020-01-01%3C/fes:Literal%3E%0A%20%20%3C/fes:PropertyIsGreaterThanOrEqualTo%3E%0A%20%3C/fes:And%3E%0A%3C/fes:Filter%3E%0A&NAMESPACES=xmlns(mapvolt,urn:mapvolt:features)",
        "AllOf(InBox(3223820 5011900 3224540 5012300), GreaterOrEqual(built, '2020-01-01'))"
    )]
    public async Task Recorded_requests_are_answered(string name, string query, string seen)
    {
        await using var server = Start();

        await AnswerAsync(server, query);

        var asked = Assert.Single(server.Source.Queries);
        if (seen.Contains('(', StringComparison.Ordinal))
        {
            Assert.Equal(seen, Text(asked.Filter!));
        }
        else if (seen != "")
        {
            var numbers = seen.Split(' ').Select(n => double.Parse(n, CultureInfo.InvariantCulture)).ToArray();
            Assert.Equal(new Box(numbers[0], numbers[1], numbers[2], numbers[3]), BoxOf(asked));
        }
        Assert.Equal(name.Contains("count", StringComparison.Ordinal), asked.Purpose == QueryPurpose.Count);
    }

    /// <summary>Each name that the Capabilities announce is taken, as clients escape it.</summary>
    [Fact]
    public async Task Every_announced_format_is_answered()
    {
        await using var server = Start();
        var root = await server.GetCapabilitiesAsync(Document);
        XNamespace ows = "http://www.opengis.net/ows/1.1";
        var names = root.Descendants(ows + "Operation")
            .Single(operation => operation.Attribute("name")!.Value == "GetFeature")
            .Elements(ows + "Parameter")
            .Single(parameter => parameter.Attribute("name")!.Value == "outputFormat")
            .Descendants(ows + "Value")
            .Select(value => value.Value)
            .ToArray();

        Assert.Equal(3, names.Length);
        foreach (var name in names)
        {
            var type = name.Contains("json", StringComparison.Ordinal) ? GeoJson : OutputFormats.Gml;
            await AnswerAsync(server, $"{Get}&OUTPUTFORMAT={Uri.EscapeDataString(name)}", type);
            await AnswerAsync(server, $"{Get}&OUTPUTFORMAT={name.Replace(' ', '+')}", type);
            await AnswerAsync(server, $"{Get}&OUTPUTFORMAT={name.Replace("; ", ";", StringComparison.Ordinal)}", type);
        }
    }

    /// <summary>The source, the Engine and the writer end a request in these ways.</summary>
    [Theory]
    [InlineData(ErrorKind.LimitReached, "", 400, "InvalidParameterValue", "count")]
    [InlineData(ErrorKind.InvalidParameter, "&FILTER=" + Outside, 400, "InvalidParameterValue", "filter")]
    [InlineData(ErrorKind.Busy, "", 503, "NoApplicableCode", null)]
    [InlineData(ErrorKind.SourceUnavailable, "", 503, "NoApplicableCode", null)]
    public async Task Errors_of_the_source_are_answered(
        ErrorKind kind,
        string more,
        int status,
        string code,
        string? locator
    )
    {
        await using var server = Start();
        server.Source.Error = new MapvoltException(kind, "Our text.");

        var error = await server.GetErrorAsync(Get + more, status);

        Assert.Equal(new OwsError(code, locator, "Our text."), error);
        await TestServer.UntilAsync(() => server.Finished == 1, "the end of the request");
        Assert.DoesNotContain(server.Log.OfMapvolt, line => line.Level >= LogLevel.Information);
        server.AssertIdle();
    }

    /// <summary>Without FILTER no value of the client reached the source, so a wrong one is our mistake.</summary>
    [Fact]
    public async Task An_invalid_parameter_without_filter_is_an_internal_error()
    {
        await using var server = Start();
        server.Source.Error = new MapvoltException(ErrorKind.InvalidParameter, "Our text.");

        var error = await server.GetErrorAsync(Get, 500);

        var id = Assert.Single(server.RequestIds);
        Assert.Equal(new OwsError("NoApplicableCode", null, $"Internal error. Request id: {id}"), error);
        await TestServer.UntilAsync(() => server.Finished == 1, "the end of the request");
        Assert.Contains(server.Log.OfMapvolt, line => line.Text.Contains(id, StringComparison.Ordinal));
    }

    /// <summary>wfs-5-7: the stored row is the reason (500, one warning), or the CRS of the request (400, no log).</summary>
    [Theory]
    [InlineData(
        "stored",
        500,
        "OperationProcessingFailed",
        "GetFeature",
        "Feature parcels.2 cannot be written: its geometry is a surface such as a TIN, or has a coordinate that is not a number or is above 1,000,000,000. Ask the operator to correct it."
    )]
    [InlineData(
        "no key",
        500,
        "OperationProcessingFailed",
        "GetFeature",
        "Layer parcels: a row has no value in its key, so it has no id. Ask the operator to choose another key."
    )]
    [InlineData(
        "no place",
        400,
        "InvalidParameterValue",
        "srsName",
        "Feature parcels.1 has no place in EPSG:4326. Use another SRSNAME, or a BBOX without it."
    )]
    public async Task A_row_that_cannot_be_written_ends_the_request(
        string reason,
        int status,
        string code,
        string locator,
        string text
    )
    {
        const string Mark = "zq7x";
        await using var server = Start();
        server.Source.Rows =
        [
            .. FakeFeatures.Numbered(3).Select(row => new Dictionary<string, string?>(row) { ["ad"] = Mark }),
        ];
        if (reason == "stored")
        {
            server.Source.Unreadable = 1;
        }
        else if (reason == "no key")
        {
            server.Source.Rows[0]["id"] = null;
        }
        else
        {
            server.Projection.HasNoPlace = true;
        }

        var error = await server.GetErrorAsync($"{Get}&SRSNAME=EPSG:4326&foo={Mark}", status);

        Assert.Equal(new OwsError(code, locator, text), error);
        await TestServer.UntilAsync(() => server.Finished == 1, "the end of the request");
        var lines = server.Log.OfMapvolt.Where(line => line.Level >= LogLevel.Information);
        if (status == 500)
        {
            var line = Assert.Single(lines);
            Assert.Equal(LogLevel.Warning, line.Level);
            Assert.Contains(Assert.Single(server.RequestIds), line.Text, StringComparison.Ordinal);
            Assert.Contains(text, line.Text, StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(lines);
        }
        Assert.DoesNotContain(server.Log.OfMapvolt, line => line.Text.Contains(Mark, StringComparison.Ordinal));
        server.AssertIdle();
    }
}
