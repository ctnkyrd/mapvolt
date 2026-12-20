using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The guard must never refuse a table that did not change. Each case is a kind of object or column that a layer can
/// read: views with and without a type, with an SRID from their rows or from the layer, materialised views, Z and M,
/// multi columns that hold single rows, curves, and a column of any kind with mixed rows. Each is read for every purpose
/// by the source that inspected it, again after a second inspection, and by a second source that never inspected it.
/// </summary>
public sealed class TableGuardCaseTests
{
    private const string Base = "reader_tests.guard_base";
    private const string Object = "reader_tests.guard_case";

    private static readonly QueryPurpose[] Purposes = [QueryPurpose.Map, QueryPurpose.Features, QueryPurpose.Count];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LayerQuery Query(LayerDefinition layer, LayerFacts facts, QueryPurpose purpose) =>
        purpose switch
        {
            QueryPurpose.Map => Layers.Query(layer, facts, Layers.Everything),
            QueryPurpose.Features => Features.Page(layer, facts, []),
            _ => Features.Count(layer, facts),
        };

    private static async Task<(int Rows, Exception? Error)> TryReadAsync(IVectorSource source, LayerQuery query)
    {
        using var lease = new TestLease();
        var rows = 0;
        try
        {
            await foreach (var chunk in source.ReadAsync([query], lease, Ct))
            {
                using (chunk)
                {
                    rows += chunk.Count;
                }
            }
            return (rows, null);
        }
        catch (Exception error)
        {
            return (rows, error);
        }
    }

    private static async Task AssertReadAsync(
        IVectorSource source,
        LayerDefinition layer,
        LayerFacts facts,
        string when
    )
    {
        foreach (var purpose in Purposes)
        {
            var read = await TryReadAsync(source, Query(layer, facts, purpose));
            Assert.True(read.Error is null, $"{purpose} {when}: {read.Error?.GetType().Name}: {read.Error?.Message}");
        }
    }

    /// <summary>
    /// <paramref name="create"/> makes <c>guard_case</c>, a table or a view, from the table <c>guard_base</c> with two
    /// points in EPSG:4326. Dropping that table also drops a view of it. <paramref name="srid"/> is the <c>srid</c> of the layer.
    /// </summary>
    [Theory]
    [InlineData("CREATE VIEW {0} AS SELECT id, geom FROM {1}", null)]
    [InlineData("CREATE VIEW {0} AS SELECT id, ST_Translate(geom, 0, 0) AS geom FROM {1}", null)]
    [InlineData("CREATE VIEW {0} AS SELECT id, ST_SetSRID(geom, 0) AS geom FROM {1}", 4326)]
    [InlineData("CREATE VIEW {0} AS SELECT id, ST_SetSRID(geom, 0) AS geom FROM {1}", 3857)]
    [InlineData("CREATE VIEW {0} AS SELECT id, ST_Transform(geom, 3857)::geometry(Point, 3857) AS geom FROM {1}", null)]
    [InlineData("CREATE VIEW {0} AS SELECT id, ST_Multi(geom)::geometry(MultiPoint, 4326) AS geom FROM {1}", null)]
    [InlineData("CREATE MATERIALIZED VIEW {0} AS SELECT id, geom FROM {1}", null)]
    [InlineData("CREATE TABLE {0} AS SELECT id, ST_Force3DM(geom)::geometry(PointM, 4326) AS geom FROM {1}", null)]
    [InlineData("CREATE TABLE {0} AS SELECT id, ST_Force4D(geom)::geometry(PointZM, 4326) AS geom FROM {1}", null)]
    [InlineData("CREATE TABLE {0} AS SELECT id, ST_Multi(geom)::geometry(MultiPoint, 4326) AS geom FROM {1}", null)]
    [InlineData(
        "CREATE TABLE {0} AS SELECT id, ST_Force3DZ(CASE WHEN id = 1 THEN geom ELSE ST_Buffer(geom, 1) END)::geometry(GeometryZ, 4326) AS geom FROM {1}",
        null
    )]
    [InlineData(
        "CREATE TABLE {0} AS SELECT id, ST_Multi(ST_MakeLine(geom, ST_Translate(geom, 1, 1)))::geometry(MultiLineString, 4326) AS geom FROM {1}",
        null
    )]
    [InlineData(
        "CREATE TABLE {0} AS SELECT id, 'SRID=4326;COMPOUNDCURVE(CIRCULARSTRING(0 0,1 1,2 0),(2 0,3 0))'::geometry(CompoundCurve, 4326) AS geom FROM {1}",
        null
    )]
    [InlineData(
        "CREATE TABLE {0} AS SELECT id, 'SRID=4326;MULTICURVE((0 0,1 1),CIRCULARSTRING(1 1,2 2,3 1))'::geometry(MultiCurve, 4326) AS geom FROM {1}",
        null
    )]
    [InlineData(
        "CREATE TABLE {0} AS SELECT id, 'SRID=4326;MULTISURFACE(CURVEPOLYGON(CIRCULARSTRING(0 0,4 0,4 4,0 4,0 0)))'::geometry(MultiSurface, 4326) AS geom FROM {1}",
        null
    )]
    public async Task An_object_that_did_not_change_is_never_refused(string create, int? srid)
    {
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Base} CASCADE;
            DROP TABLE IF EXISTS {Object};
            CREATE TABLE {Base} (id int PRIMARY KEY, geom geometry(Point, 4326));
            INSERT INTO {Base} VALUES (1, 'SRID=4326;POINT(29 41)'), (2, 'SRID=4326;POINT(32.85 39.93)');
            {string.Format(System.Globalization.CultureInfo.InvariantCulture, create, Object, Base)};
            """
        );
        var layer = Layers.Layer(Object, srid: srid, key: ["id"]) with { Name = "steady" };
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var facts = await source.InspectAsync(layer, Ct);

        await AssertReadAsync(source, layer, facts, "after the first inspection");
        await source.InspectAsync(layer, Ct);
        await AssertReadAsync(source, layer, facts, "after a second inspection");
        await using var other = ReaderDatabase.Sources();
        await AssertReadAsync(other.Get("city"), layer, facts, "by a source that never inspected it");
    }

    /// <summary>
    /// One table with two geometry columns, one layer on each. What the source knows of the table is kept per column,
    /// so an inspection of one layer never makes the other one look changed.
    /// </summary>
    [Fact]
    public async Task Two_layers_on_two_geometry_columns_of_one_table_are_both_read()
    {
        await RecreateAsync(
            "geom geometry(Point, 4326), centre geometry(MultiPoint, 3857)",
            "'SRID=4326;POINT(29 41)', 'SRID=3857;MULTIPOINT(1 1)'"
        );
        var (first, second) = (
            Layers.Layer(Object, geometry: "geom", key: ["id"]) with
            {
                Name = "first",
            },
            Layers.Layer(Object, geometry: "centre", key: ["id"]) with
            {
                Name = "second",
            }
        );
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var firstFacts = await source.InspectAsync(first, Ct);
        var secondFacts = await source.InspectAsync(second, Ct);

        await AssertReadAsync(source, first, firstFacts, "of the layer on geom");
        await AssertReadAsync(source, second, secondFacts, "of the layer on centre");
    }

    /// <summary>
    /// A column of any kind made again as one of a single kind, and the other way round; both take multiple shapes.
    /// The facts of the old column say nothing about the kind, or the wrong one, so the read is refused like any other changed table.
    /// </summary>
    [Theory]
    [InlineData("geom geometry(Geometry, 3857)", "geom geometry(MultiPoint, 3857)")]
    [InlineData("geom geometry(MultiPoint, 3857)", "geom geometry(Geometry, 3857)")]
    public async Task A_column_whose_kind_became_open_or_closed_is_refused_for_the_old_facts(
        string before,
        string after
    )
    {
        await RecreateAsync(before, "'SRID=3857;MULTIPOINT(1 1)'");
        var layer = Layers.Layer(Object) with { Name = "kinds" };
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var old = await source.InspectAsync(layer, Ct);
        await RecreateAsync(after, "'SRID=3857;MULTIPOINT(1 1)'");
        await source.InspectAsync(layer, Ct);

        foreach (var purpose in Purposes)
        {
            var read = await TryReadAsync(source, Query(layer, old, purpose));
            var error = Assert.IsType<MapvoltException>(read.Error);
            Assert.Equal((ErrorKind.SourceUnavailable, "kinds"), (error.Kind, error.StaleLayer));
            Assert.Equal(0, read.Rows);
        }
    }

    /// <summary>Drops both objects of these tests and makes <c>guard_case</c> a table with one row.</summary>
    private static Task RecreateAsync(string columns, string values) =>
        ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Base} CASCADE;
            DROP TABLE IF EXISTS {Object};
            CREATE TABLE {Object} (id int PRIMARY KEY, {columns});
            INSERT INTO {Object} VALUES (1, {values});
            """
        );
}
