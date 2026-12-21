using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Queries;
using Mapvolt.Sources.PostGis.Tables;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A geometry column whose type is a domain over geometry. A call to PostGIS gets the column cast to geometry, so that
/// no function made for the domain is chosen instead. The cast must not cost the spatial index. The statements run on
/// a connection with the search path that a source fixes, pg_catalog and pg_temp, so that PostGIS is found only
/// through the names in our SQL.
/// </summary>
public sealed class DomainGeometryTests : IAsyncLifetime
{
    private const string Schema = "pinned_domain";
    private const string Pinned = "pg_catalog, pg_temp";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // 20,000 points on a grid of 1 m, with the spatial index and statistics, so that the planner prefers the index for a
    // small box. Ids 1 to 200 lie in the first row of the grid.
    private const string Setup = $"""
        DROP SCHEMA IF EXISTS {Schema} CASCADE;
        CREATE SCHEMA {Schema};
        CREATE DOMAIN {Schema}.place AS public.geometry(Point, 3857);
        CREATE TABLE {Schema}.sites (id int4 PRIMARY KEY, label text, geom {Schema}.place) WITH (autovacuum_enabled = false);
        INSERT INTO {Schema}.sites
          SELECT i, 's' || i, public.ST_SetSRID(public.ST_MakePoint((i - 1) % 200, (i - 1) / 200), 3857)
          FROM generate_series(1, 20000) i;
        CREATE INDEX sites_geom ON {Schema}.sites USING gist (geom);
        ANALYZE {Schema}.sites;
        """;

    private static readonly Box _firstTen = new(-0.5, -0.5, 9.5, 0.5);

    public async ValueTask InitializeAsync()
    {
        TestDatabase.ConnectionString(); // skips the test without a database
        await ReaderDatabase.RunAsync(Setup);
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        }
    }

    private static LayerDefinition Sites(Box? extent) => Layers.Layer($"{Schema}.sites", extent: extent);

    /// <summary>Read on a normal connection: the inspection under the fixed path has tests of its own.</summary>
    private static async Task<TableInfo> TableAsync(LayerDefinition layer)
    {
        await using var connection = await RawConnection.OpenAsync(null);
        return await new Catalog(connection, Ct).FindTableAsync(layer);
    }

    [Fact]
    public async Task A_domain_geometry_layer_is_inspected_and_its_maps_pages_and_counts_are_read()
    {
        var layer = Sites(new Box(0, 0, 199, 99));
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");

        var facts = await source.InspectAsync(layer, Ct);
        var map = await Layers.ReadAsync(source, [Layers.Query(layer, facts, _firstTen)], ct: Ct);
        var page = await Features.ReadAsync(source, Features.Page(layer, facts, ["label"], box: _firstTen));
        var count = await Features.ReadAsync(source, Features.Count(layer, facts, _firstTen));

        Assert.Equal(("geom", GeometryKind.Point, "EPSG:3857"), (facts.GeometryColumn, facts.OnlyKind, facts.Crs.Id));
        Assert.Equal(["id"], facts.Key);
        Assert.Equal(Enumerable.Range(1, 10).Select(i => (long)i), map.Ids());
        Assert.Equal(Enumerable.Range(1, 10).Select(i => $"s{i}"), page.Column(1));
        Assert.Equal("10", Assert.Single(Assert.Single(count.Rows).Values));

        // The same statements with the fixed search path. Today they find PostGIS only through the path.
        var table = await TableAsync(layer);
        await using var pinned = await RawConnection.OpenAsync(Pinned);
        foreach (
            var query in new[]
            {
                Layers.Query(layer, facts, _firstTen),
                Features.Page(layer, facts, ["label"], box: _firstTen),
                Features.Count(layer, facts, _firstTen),
            }
        )
        {
            var rows = await RawConnection.RowsAsync(
                pinned,
                MapQuery.Build(query, table, GeometryEncoding.Twkb)!,
                false
            );
            Assert.StartsWith(
                query.Purpose == QueryPurpose.Count ? "1 rows\n10" : "10 rows\n",
                rows,
                StringComparison.Ordinal
            );
        }
    }

    /// <summary>The spatial index on the domain column serves the box of a map, a page and a number.</summary>
    [Fact]
    public async Task The_plans_of_the_built_statements_use_the_spatial_index()
    {
        var layer = Sites(new Box(0, 0, 199, 99));
        await using var sources = ReaderDatabase.Sources();
        var facts = await sources.Get("city").InspectAsync(layer, Ct);
        var table = await TableAsync(layer);
        await using var pinned = await RawConnection.OpenAsync(Pinned);

        foreach (
            var (what, query) in new[]
            {
                ("map", Layers.Query(layer, facts, _firstTen)),
                ("page", Features.Page(layer, facts, ["label"], box: _firstTen)),
                ("count", Features.Count(layer, facts, _firstTen)),
            }
        )
        {
            var plan = await RawConnection.PlanAsync(pinned, MapQuery.Build(query, table, GeometryEncoding.Twkb)!);
            Assert.True(plan.Contains("sites_geom", StringComparison.Ordinal), $"{what}:\n{plan}");
        }
    }

    /// <summary>
    /// Without an extent in the document, the inspection looks for one. ST_EstimatedExtent of PostGIS 3.7 refuses a
    /// domain column with XX000 "must be a geometry or geography", and the driver closes the connection after it. So a
    /// domain column never asks for the estimate: its 20,000 rows are below the limit, and the extent is measured.
    /// </summary>
    [Fact]
    public async Task A_domain_geometry_layer_without_an_extent_gets_its_measured_extent()
    {
        await using var sources = ReaderDatabase.Sources();

        var facts = await sources.Get("city").InspectAsync(Sites(extent: null), Ct);

        Assert.Equal(new Box(0, 0, 199, 99), facts.Extent);
        Assert.DoesNotContain(facts.Warnings, w => w.Contains("is not known", StringComparison.Ordinal));
    }

    /// <summary>Above the limit of rows for the exact extent, the inspection warns, and it does not fail.</summary>
    [Fact]
    public async Task A_domain_geometry_layer_above_the_row_limit_gets_the_warning_and_no_error()
    {
        await using var sources = ReaderDatabase.Sources(limits: new PostGisLimits { ExactExtentRows = 10_000 });

        var facts = await sources.Get("city").InspectAsync(Sites(extent: null), Ct);

        Assert.Null(facts.Extent);
        Assert.Contains(facts.Warnings, w =>
            w.StartsWith($"The extent of {Schema}.sites is not known", StringComparison.Ordinal)
        );
    }
}
