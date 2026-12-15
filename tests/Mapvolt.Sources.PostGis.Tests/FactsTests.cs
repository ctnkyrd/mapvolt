using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>What WFS needs to know about a table: its geometry column, single or multiple shapes, and the extent.</summary>
public sealed class FactsTests
{
    private static async Task<LayerFacts> InspectAsync(LayerDefinition layer)
    {
        TestDatabase.ConnectionString();
        await using var sources = ReaderDatabase.Sources();
        return await sources.Get("city").InspectAsync(layer, TestContext.Current.CancellationToken);
    }

    /// <summary>One column per declared type. "untyped" takes every shape.</summary>
    [Theory]
    [InlineData("Point", false)]
    [InlineData("LineString", false)]
    [InlineData("Polygon", false)]
    [InlineData("PointZ", false)]
    [InlineData("PolygonZM", false)]
    [InlineData("CircularString", false)]
    [InlineData("CurvePolygon", false)]
    [InlineData("MultiPoint", true)]
    [InlineData("MultiLineString", true)]
    [InlineData("MultiPolygon", true)]
    [InlineData("MultiPolygonZ", true)]
    [InlineData("MultiCurve", true)]
    [InlineData("MultiSurface", true)]
    [InlineData("GeometryCollection", true)]
    [InlineData("Geometry", true)]
    [InlineData("untyped", true)]
    public async Task Only_a_type_for_single_shapes_says_that_no_multiple_one_comes(string type, bool multi)
    {
        TestDatabase.ConnectionString();
        var column = type == "untyped" ? "geometry" : $"geometry({type}, 3857)";
        await ReaderDatabase.RunAsync(
            $"DROP TABLE IF EXISTS reader_tests.kinds; CREATE TABLE reader_tests.kinds (id int PRIMARY KEY, geom {column})"
        );

        var facts = await InspectAsync(Layers.Layer("reader_tests.kinds", srid: type == "untyped" ? 3857 : null));

        Assert.Equal(multi, facts.Multi);
    }

    [Fact]
    public async Task The_geometry_column_is_named_also_when_the_document_does_not_name_it()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.odd_names;
            CREATE TABLE reader_tests.odd_names (id int PRIMARY KEY, "Şekil ""1"" a" geometry(Point, 3857));
            """
        );

        Assert.Equal("Şekil \"1\" a", (await InspectAsync(Layers.Layer("reader_tests.odd_names"))).GeometryColumn);
        Assert.Equal("geom", (await InspectAsync(Layers.Layer("reader_tests.road_view", key: ["id"]))).GeometryColumn);
        Assert.Equal(
            "centre",
            (await InspectAsync(Layers.Layer("reader_tests.parcels", geometry: "centre"))).GeometryColumn
        );
    }

    /// <summary>The layer is offered and drawn. Only the place of its rows is not known, and nobody invents one.</summary>
    [Theory]
    [InlineData("no rows", "")]
    [InlineData(
        "rows without a place",
        "INSERT INTO reader_tests.nowhere VALUES (1, NULL), (2, 'SRID=3857;POINT EMPTY');"
    )]
    public async Task An_extent_that_nobody_knows_is_null_with_a_warning(string name, string rows)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.nowhere;
            CREATE TABLE reader_tests.nowhere (id int PRIMARY KEY, geom geometry(Point, 3857));
            CREATE INDEX ON reader_tests.nowhere USING gist (geom);
            {rows}
            ANALYZE reader_tests.nowhere;
            """
        );
        var layer = Layers.Layer("reader_tests.nowhere");

        var facts = await InspectAsync(layer);

        Assert.True(facts.Extent is null, $"{name}: {facts.Extent}");
        Assert.Contains("The extent of reader_tests.nowhere is not known", Assert.Single(facts.Warnings));
        Assert.Equal(new Box(1, 2, 3, 4), (await InspectAsync(layer with { Extent = new Box(1, 2, 3, 4) })).Extent);
        Assert.Equal(0, (await Layers.ReadAsync(layer, box: Layers.Everything)).Rows);
    }

    /// <summary>
    /// PostgreSQL cannot order a json, so no page can be read by it. Without a key WFS does not offer the layer, and maps
    /// go on. A jsonb has an order.
    /// </summary>
    [Theory]
    [InlineData("json", "doc")]
    [InlineData("json", "id", "doc")]
    [InlineData("jsonb", "doc")]
    [InlineData("jsonb", "id", "doc")]
    public async Task A_key_with_a_json_column_is_no_key(string type, params string[] key)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $$"""
            DROP TABLE IF EXISTS reader_tests.documents;
            CREATE TABLE reader_tests.documents (id int, doc {{type}}, geom geometry(Point, 3857));
            INSERT INTO reader_tests.documents VALUES (1, '{"a": 1}', 'SRID=3857;POINT(1 2)');
            CREATE INDEX ON reader_tests.documents USING gist (geom);
            ANALYZE reader_tests.documents;
            """
        );
        var layer = Layers.Layer("reader_tests.documents", key: key);

        var facts = await InspectAsync(layer);

        Assert.Equal(type == "json" ? [] : key, facts.Key);
        Assert.False(facts.KeyIsUnique);
        Assert.Equal(
            type == "json",
            facts.Warnings.Any(w =>
                w.Contains("doc", StringComparison.Ordinal)
                && w.Contains("json", StringComparison.Ordinal)
                && w.Contains("WFS", StringComparison.Ordinal)
            )
        );
        Assert.Equal(1, (await Layers.ReadAsync(layer, box: Layers.Everything)).Rows);
    }
}
