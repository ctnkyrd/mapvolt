using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.WfsOverDatabase;

namespace Mapvolt.Host.Tests;

/// <summary>GetFeature against PostGIS, second part: boxes (test 27) and the table of errors (test 31).</summary>
public sealed partial class GetFeatureDatabaseTests
{
    private static async Task<(string Code, string? Locator, string Text, string? RetryAfter)> ErrorAsync(
        WfsOverDatabase server,
        string query,
        int status
    )
    {
        var (got, body, response) = await server.GetAsync(query);
        using (response)
        {
            Assert.True(got == status, $"{got} for {query}\n{body}");
            Assert.DoesNotContain(WfsDatabase.Schema, body, StringComparison.Ordinal);
            var exception = XElement.Parse(body).Element(_ows + "Exception")!;
            return (
                exception.Attribute("exceptionCode")!.Value,
                exception.Attribute("locator")?.Value,
                exception.Element(_ows + "ExceptionText")!.Value,
                response.Headers.RetryAfter?.ToString()
            );
        }
    }

    // ---- 27 ----

    private const string PlacesInside = "ST_X(geom) BETWEEN 30.5 AND 35.5 AND ST_Y(geom) BETWEEN 37.2 AND 39.8";

    [Theory]
    [InlineData("37.2,30.5,39.8,35.5", "urn:ogc:def:crs:EPSG::4326")]
    [InlineData("37.2,30.5,39.8,35.5", "http://www.opengis.net/def/crs/EPSG/0/4326")]
    [InlineData("30.5,37.2,35.5,39.8", "EPSG:4326")]
    [InlineData("30.5,37.2,35.5,39.8", "http://www.opengis.net/gml/srs/epsg.xml#4326")]
    [InlineData("30.5,37.2,35.5,39.8", "CRS:84")]
    [InlineData("30.5,37.2,35.5,39.8", "urn:ogc:def:crs:OGC:1.3:CRS84")]
    [InlineData("30.5,37.2,35.5,39.8", "OGC:CRS84")]
    [InlineData("30.5,37.2,35.5,39.8", "http://www.opengis.net/def/crs/OGC/1.3/CRS84")]
    [InlineData("37.2,30.5,39.8,35.5", null)]
    [InlineData("3857", "EPSG:3857")]
    public async Task A_box_in_each_form_finds_the_same_rows_as_bbox_and_in_filter(string corners, string? srs)
    {
        if (corners == "3857")
        {
            corners = await MercatorCornersAsync();
        }
        await using var server = await StartAsync(Layer("places", "places"));
        var expected = await WfsDatabase.IdsAsync(PlacesInside, "places");
        Assert.Equal(25, expected.Count); // 5 longitudes x 5 latitudes

        var bbox = $"&BBOX={corners}" + (srs is null ? "" : "," + Uri.EscapeDataString(srs));
        var filter = Fes(Envelope(corners, srs));

        Assert.Equal(expected, Ids(await PageAsync(server, Q("places", bbox))).Order());
        Assert.Equal(expected, Ids(await PageAsync(server, Q("places", filter))).Order());
        Assert.Equal(expected.Count, await HitsAsync(server, Q("places", bbox), json: false));
        Assert.Equal(expected.Count, await HitsAsync(server, Q("places", filter), json: true));
    }

    /// <summary>The corners of the box in 3857, by PostGIS. Mercator keeps a box a box.</summary>
    private static async Task<string> MercatorCornersAsync()
    {
        await using var connection = new Npgsql.NpgsqlConnection(Mapvolt.Testing.TestDatabase.ConnectionString());
        await connection.OpenAsync(Ct);
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT ST_XMin(b)::text || ',' || ST_YMin(b) || ',' || ST_XMax(b) || ',' || ST_YMax(b) FROM "
                + "(SELECT ST_Transform(ST_MakeEnvelope(30.5, 37.2, 35.5, 39.8, 4326), 3857) b) s",
            connection
        );
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    [Theory]
    [InlineData("many", "&BBOX=-1e8,-1e8,1e8,1e8,EPSG:3857", 25_000)]
    [InlineData("many", "&BBOX=1500,500,1500,500,EPSG:3857", 1)]
    [InlineData("many", "&BBOX=1e7,1e7,1.1e7,1.1e7,EPSG:3857", 0)]
    [InlineData("places", "&BBOX=200,0,210,10,CRS:84", 0)]
    public async Task Large_point_and_outside_boxes(string layer, string bbox, int count)
    {
        await using var server = await StartAsync(Layer(layer, layer));

        var (ids, _) = await FollowAsync(server, Q(layer, bbox));

        Assert.Equal(count, ids.Count);
        Assert.Equal(count, await HitsAsync(server, Q(layer, bbox), json: false));
        if (count == 1)
        {
            Assert.Equal([1L], ids);
        }
    }

    // ---- 31 ----

    [Fact]
    public async Task A_page_beyond_the_memory_of_pages_is_refused_with_count()
    {
        await using var server = await StartAsync(Layer("big", "big"), memory: 32L << 20);

        var error = await ErrorAsync(server, Q("big"), 400);

        Assert.Equal(("InvalidParameterValue", "count"), (error.Code, error.Locator));
        AssertNoLog(server);
    }

    [Theory]
    [InlineData("u", "PropertyIsEqualTo", "not-a-uuid")]
    [InlineData("state", "PropertyIsLessThan", "mid")]
    [InlineData("d", "PropertyIsEqualTo", "01/02/2026")]
    [InlineData("tags", "PropertyIsEqualTo", "1")]
    [InlineData("n", "PropertyIsEqualTo", "x")]
    [InlineData("n", "PropertyIsLessThan", "1.5x")]
    public async Task A_value_that_does_not_fit_its_column_is_refused_with_filter(
        string column,
        string comparison,
        string value
    )
    {
        await using var server = await StartAsync(Layer("odd", "odd"));
        var query = Q(
            "odd",
            Fes(
                $"<fes:{comparison}><fes:ValueReference>{column}</fes:ValueReference><fes:Literal>{value}</fes:Literal></fes:{comparison}>"
            )
        );

        var error = await ErrorAsync(server, query, 400);

        TestContext.Current.TestOutputHelper?.WriteLine(error.Text);
        Assert.Equal(("InvalidParameterValue", "filter"), (error.Code, error.Locator));
        AssertNoLog(server);
    }

    /// <summary>
    /// A text for the client names the column, never a type that the operator made, nor an inner name of
    /// PostgreSQL.
    /// </summary>
    [Theory]
    [InlineData("state", "PropertyIsLessThan", "mid", "level")]
    [InlineData("tags", "PropertyIsEqualTo", "1", "_int4")]
    [InlineData("d", "PropertyIsEqualTo", "01/02/2026", "day")]
    public async Task The_text_names_no_type_of_the_database(
        string column,
        string comparison,
        string value,
        string type
    )
    {
        await using var server = await StartAsync(Layer("odd", "odd"));
        var query = Q(
            "odd",
            Fes(
                $"<fes:{comparison}><fes:ValueReference>{column}</fes:ValueReference><fes:Literal>{value}</fes:Literal></fes:{comparison}>"
            )
        );

        var error = await ErrorAsync(server, query, 400);

        Assert.DoesNotContain(type, error.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stored_row_that_cannot_be_written_is_an_internal_error_with_one_warning()
    {
        await using var server = await StartAsync(Layer("odd", "odd"));

        var error = await ErrorAsync(server, Q("odd"), 500);

        Assert.Equal(
            (
                "OperationProcessingFailed",
                "GetFeature",
                "Feature odd.2 cannot be written: its geometry is a surface such as a TIN, or has a coordinate that is not a number or is above 1,000,000,000. Ask the operator to correct it."
            ),
            (error.Code, error.Locator, error.Text)
        );
        var id = Assert.Single(server.RequestIds);
        var line = Assert.Single(server.Log.OfMapvolt, l => l.Level >= LogLevel.Information);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains(id, line.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_row_without_a_place_in_the_asked_crs_is_refused_with_srsname()
    {
        await using var server = await StartAsync(Layer("polar", "polar"));

        var error = await ErrorAsync(server, Q("polar", "&SRSNAME=EPSG:3857"), 400);

        Assert.Equal(
            (
                "InvalidParameterValue",
                "srsName",
                "Feature polar.2 has no place in EPSG:3857. Use another SRSNAME, or a BBOX without it."
            ),
            (error.Code, error.Locator, error.Text)
        );
        AssertNoLog(server);
    }

    [Fact]
    public async Task A_query_beyond_the_deadline_is_busy()
    {
        await using var server = await StartAsync(
            Layer("slow", "slow", "    key: id\n    extent: [0, 0, 200000, 125000]\n"),
            limits: "limits: { deadline: 1s }"
        );
        await WfsDatabase.RunAsync($"UPDATE {WfsDatabase.Schema}.pause SET seconds = 3");
        try
        {
            var page = await ErrorAsync(server, Q("slow"), 503);
            var hits = await ErrorAsync(server, Q("slow", "&RESULTTYPE=hits"), 503);

            Assert.Equal("5", page.RetryAfter);
            Assert.Equal("5", hits.RetryAfter);
        }
        finally
        {
            await WfsDatabase.RunAsync($"UPDATE {WfsDatabase.Schema}.pause SET seconds = 0");
        }
    }

    [Fact]
    public async Task A_dropped_table_is_unavailable_also_with_filter()
    {
        await using var server = await StartAsync(Layer("gone", "gone"));
        await WfsDatabase.RunAsync($"DROP TABLE {WfsDatabase.Schema}.gone");

        foreach (var more in new[] { "", Fes(Equal("id", "1")), "&RESULTTYPE=hits" })
        {
            var error = await ErrorAsync(server, Q("gone", more), 503);
            Assert.Equal("5", error.RetryAfter);
        }
    }

    /// <summary>Security review of 10a/10b: an error of the layer's own condition is never a 400 of the client.</summary>
    [Theory]
    [InlineData("changing", "RENAME COLUMN kind TO kind_old")]
    [InlineData("retyped", "ALTER COLUMN kind TYPE integer USING length(kind)")]
    public async Task A_changed_column_of_the_layer_filter_is_unavailable_also_with_filter(string table, string change)
    {
        await using var server = await StartAsync(Layer(table, table, "    filter: { kind: [a, b] }\n"));
        Assert.Equal([1L], Ids(await PageAsync(server, Q(table))));
        await WfsDatabase.RunAsync($"ALTER TABLE {WfsDatabase.Schema}.{table} {change}");

        foreach (var more in new[] { "", Fes(Equal("id", "1")), Fes(Equal("id", "1")) + "&RESULTTYPE=hits" })
        {
            var error = await ErrorAsync(server, Q(table, more), 503);
            TestContext.Current.TestOutputHelper?.WriteLine(error.Text);
        }
    }

    private static void AssertNoLog(WfsOverDatabase server) =>
        Assert.DoesNotContain(server.Log.OfMapvolt, line => line.Level >= LogLevel.Information);
}
