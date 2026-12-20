using Mapvolt.Core;
using Mapvolt.Projection;
using Mapvolt.Sources.PostGis.Tables;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Before a statement is built, the source compares what it knows of the table with the geometry facts of the query:
/// geometry column, kind, single or multi, and the SRID where the column declares one. If they differ, nothing is
/// read, and the error names the layer, so that the host can inspect it again. PostgreSQL never checks these facts:
/// old facts beside a new table give a map in the wrong place, complete and without an error.
/// </summary>
public sealed class TableGuardTests
{
    private const string Table = "reader_tests.guarded";

    private static readonly QueryPurpose[] Purposes = [QueryPurpose.Map, QueryPurpose.Features, QueryPurpose.Count];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LayerDefinition Named(string name, int? srid = null, string[]? properties = null) =>
        Layers.Layer(Table, srid: srid, properties: properties) with
        {
            Name = name,
        };

    /// <summary>Drops the table and creates it with these columns and these two rows.</summary>
    private static Task CreateAsync(string columns, string first, string second) =>
        ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Table};
            CREATE TABLE {Table} (id int PRIMARY KEY, {columns});
            INSERT INTO {Table} VALUES (1, {first}), (2, {second});
            """
        );

    private static Task InSrid4326Async() =>
        CreateAsync("geom geometry(Point, 4326)", "'SRID=4326;POINT(29 41)'", "'SRID=4326;POINT(32.85 39.93)'");

    /// <summary>The same two places, in web Mercator.</summary>
    private static Task InSrid3857Async() =>
        CreateAsync(
            "geom geometry(Point, 3857)",
            "ST_Transform('SRID=4326;POINT(29 41)'::geometry, 3857)",
            "ST_Transform('SRID=4326;POINT(32.85 39.93)'::geometry, 3857)"
        );

    private static LayerQuery Query(LayerDefinition layer, LayerFacts facts, QueryPurpose purpose) =>
        purpose switch
        {
            QueryPurpose.Map => Layers.Query(layer, facts, Layers.Everything),
            QueryPurpose.Features => Features.Page(layer, facts, []),
            _ => Features.Count(layer, facts),
        };

    /// <summary>How many chunks came, all their bytes, and the error that ended the read, if any.</summary>
    private static async Task<(int Chunks, int Rows, string Bytes, Exception? Error)> TryReadAsync(
        IVectorSource source,
        LayerQuery query,
        IMemoryLease? lease = null
    )
    {
        using var own = new TestLease();
        var (chunks, rows, bytes) = (0, 0, new List<byte>());
        try
        {
            await foreach (var chunk in source.ReadAsync([query], lease ?? own, Ct))
            {
                using (chunk)
                {
                    (chunks, rows) = (chunks + 1, rows + chunk.Count);
                    bytes.AddRange(chunk.Data);
                }
            }

            return (chunks, rows, Convert.ToHexString([.. bytes]), null);
        }
        catch (Exception error)
        {
            return (chunks, rows, Convert.ToHexString([.. bytes]), error);
        }
    }

    /// <summary>No chunk, and the text of every table that changed, without an inner exception, naming the layer.</summary>
    private static async Task AssertRefusedAsync(
        IVectorSource source,
        LayerDefinition layer,
        LayerFacts facts,
        IMemoryLease? lease = null
    )
    {
        foreach (var purpose in Purposes)
        {
            var read = await TryReadAsync(source, Query(layer, facts, purpose), lease);
            Assert.True(
                read.Error is MapvoltException && read.Chunks == 0,
                $"{purpose} of {layer.Name} with old facts gave {read.Chunks} chunks with {read.Rows} rows and "
                    + (read.Error is null ? "no error." : $"{read.Error.GetType().Name}: {read.Error.Message}")
            );
            var error = (MapvoltException)read.Error!;
            Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
            Assert.Equal(
                $"Source city, layer {layer.Name}: the table has changed since the configuration was loaded. "
                    + "Ask the operator to check it.",
                error.Message
            );
            Assert.Null(error.InnerException);
            Assert.Equal(layer.Name, error.StaleLayer);
        }
    }

    private static async Task<int> RowsAsync(IVectorSource source, LayerDefinition layer, LayerFacts facts)
    {
        var read = await TryReadAsync(source, Query(layer, facts, QueryPurpose.Map));
        Assert.True(read.Error is null, $"{layer.Name}: {read.Error}");
        return read.Rows;
    }

    [Fact]
    public async Task A_table_made_again_with_another_SRID_is_refused_for_the_old_facts()
    {
        await InSrid4326Async();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Named("guarded");
        var old = await source.InspectAsync(layer, Ct);
        Assert.Equal(2, await RowsAsync(source, layer, old));

        await InSrid3857Async();
        var now = await source.InspectAsync(layer, Ct);

        await AssertRefusedAsync(source, layer, old);
        Assert.Equal(2, await RowsAsync(source, layer, now));
        // A source that never saw the table looks it up for the read, and compares what it found.
        await using var fresh = ReaderDatabase.Sources();
        await AssertRefusedAsync(fresh.Get("city"), layer, old);
    }

    /// <summary>
    /// Two layers share one entry of what the source knows of a table. An inspection that fails changes nothing; one
    /// that succeeds refreshes the entry for both, and the other layer is then refused for its old facts.
    /// </summary>
    [Fact]
    public async Task A_layer_on_a_table_that_another_layer_inspected_again_is_refused_for_its_old_facts()
    {
        await InSrid4326Async();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var (drawn, misfit) = (Named("drawn"), Named("misfit", properties: ["extra"]));
        var old = await source.InspectAsync(drawn, Ct);
        var refused = await Assert.ThrowsAsync<MapvoltException>(async () => await source.InspectAsync(misfit, Ct));
        Assert.Equal(ErrorKind.InvalidParameter, refused.Kind);
        Assert.Equal(2, await RowsAsync(source, drawn, old));

        await InSrid3857Async();
        await ReaderDatabase.RunAsync($"ALTER TABLE {Table} ADD COLUMN extra text");
        await source.InspectAsync(misfit, Ct);

        await AssertRefusedAsync(source, drawn, old);
    }

    [Theory]
    [InlineData("geom geometry(Point, 3857)", "shape geometry(Point, 3857)", "POINT(1 1)", "POINT(1 1)")]
    [InlineData(
        "geom geometry(Point, 3857)",
        "geom geometry(Polygon, 3857)",
        "POINT(1 1)",
        "POLYGON((0 0,1 0,1 1,0 0))"
    )]
    [InlineData(
        "geom geometry(Polygon, 3857)",
        "geom geometry(MultiPolygon, 3857)",
        "POLYGON((0 0,1 0,1 1,0 0))",
        "MULTIPOLYGON(((0 0,1 0,1 1,0 0)))"
    )]
    public async Task Another_geometry_column_kind_or_multiplicity_is_refused_for_the_old_facts(
        string before,
        string after,
        string shapeBefore,
        string shapeAfter
    )
    {
        await CreateAsync(before, $"'SRID=3857;{shapeBefore}'", $"'SRID=3857;{shapeBefore}'");
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Named("changing");
        var old = await source.InspectAsync(layer, Ct);
        Assert.Equal(2, await RowsAsync(source, layer, old));

        await CreateAsync(after, $"'SRID=3857;{shapeAfter}'", $"'SRID=3857;{shapeAfter}'");
        var now = await source.InspectAsync(layer, Ct);

        await AssertRefusedAsync(source, layer, old);
        Assert.Equal(2, await RowsAsync(source, layer, now));
    }

    /// <summary>A table that did not change is read as before, to the byte, for every purpose.</summary>
    [Theory]
    [InlineData("geom geometry(Point, 4326)", "POINT(29 41)", null)]
    [InlineData("geom geometry(PointZ, 4326)", "POINT(29 41 7)", null)]
    [InlineData("geom geometry(MultiPolygon, 3857)", "MULTIPOLYGON(((0 0,1 0,1 1,0 0)))", null)]
    [InlineData("geom geometry(Geometry, 3857)", "LINESTRING(0 0,5 5)", null)]
    [InlineData("geom geometry(CurvePolygon, 3857)", "CURVEPOLYGON(CIRCULARSTRING(0 0,4 0,4 4,0 4,0 0))", null)]
    [InlineData("geom geometry(Point)", "POINT(29 41)", 4326)]
    [InlineData("geom geometry", "POINT(29 41)", 3857)]
    public async Task A_table_that_did_not_change_is_read_as_before(string column, string shape, int? srid)
    {
        var value = srid is null ? $"'SRID={(column.Contains("4326") ? 4326 : 3857)};{shape}'" : $"'{shape}'";
        await CreateAsync(column, value, value);
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Named("steady", srid);
        var facts = await source.InspectAsync(layer, Ct);
        var before = await Task.WhenAll(Purposes.Select(p => TryReadAsync(source, Query(layer, facts, p))));

        var again = await source.InspectAsync(layer, Ct);
        Assert.Equal(Geometry(facts), Geometry(again));
        foreach (var (purpose, first) in Purposes.Zip(before))
        {
            var second = await TryReadAsync(source, Query(layer, facts, purpose));
            Assert.True(first.Error is null && second.Error is null, $"{purpose}: {first.Error ?? second.Error}");
            Assert.Equal((first.Chunks, first.Rows, first.Bytes), (second.Chunks, second.Rows, second.Bytes));
        }
    }

    private static (string, GeometryKind?, string?, bool) Geometry(LayerFacts facts) =>
        (facts.Crs.Id, facts.OnlyKind, facts.GeometryColumn, facts.Multi);

    /// <summary>
    /// A column that declares no SRID: two layers that give it different ones share one entry of what the source knows,
    /// and each still reads with its own facts. The SRID is not compared there.
    /// </summary>
    [Theory]
    [InlineData("geom geometry(Point)")]
    [InlineData("geom geometry")]
    public async Task Two_layers_that_give_a_column_without_SRID_different_ones_are_both_read(string column)
    {
        await CreateAsync(column, "'POINT(29 41)'", "'POINT(32.85 39.93)'");
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var (first, second) = (Named("first", 4326), Named("second", 3857));
        var firstFacts = await source.InspectAsync(first, Ct);
        var secondFacts = await source.InspectAsync(second, Ct);
        Assert.Equal(("EPSG:4326", "EPSG:3857"), (firstFacts.Crs.Id, secondFacts.Crs.Id));

        foreach (var purpose in Purposes)
        {
            var read = await TryReadAsync(source, Query(first, firstFacts, purpose));
            Assert.True(read.Error is null && read.Chunks > 0, $"{purpose} of first: {read.Error}");
        }
        Assert.Equal(2, await RowsAsync(source, first, firstFacts));
        Assert.Equal(2, await RowsAsync(source, second, secondFacts));
    }

    /// <summary>It runs once per layer of every request, so it allocates nothing, whether the facts fit or not.</summary>
    [Fact]
    public async Task The_comparison_allocates_nothing()
    {
        await InSrid4326Async();
        await using var sources = ReaderDatabase.Sources();
        var layer = Named("counted");
        var facts = await sources.Get("city").InspectAsync(layer, Ct);
        await using var connection = new NpgsqlConnection(TestDatabase.ConnectionString());
        await connection.OpenAsync(Ct);
        var table = await new Catalog(connection, Ct).FindTableAsync(layer);
        var mercator = new ClosedFormProjection().Resolve("EPSG:3857");

        foreach (
            var (given, fits) in new[]
            {
                (facts, true),
                (facts with { Crs = mercator }, false),
                (facts with { OnlyKind = GeometryKind.Line }, false),
                (facts with { Multi = !facts.Multi }, false),
                (facts with { GeometryColumn = "shape" }, false),
                (facts with { GeometryColumn = null }, false),
            }
        )
        {
            Assert.True(table.Fits(given) == fits, $"Fits is not {fits} for {given}.");
            for (var i = 0; i < 1_000; i++)
            {
                table.Fits(given);
            }

            var least = long.MaxValue;
            for (var round = 0; round < 7; round++)
            {
                var bytes = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < 10_000; i++)
                {
                    table.Fits(given);
                }
                least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - bytes);
            }

            Assert.True(least == 0, $"10,000 comparisons allocated {least:N0} bytes, with facts that fit: {fits}.");
        }
    }

    /// <summary>The inspection and the comparison use one text for the CRS of an SRID, the one that the projection knows.</summary>
    [Theory]
    [InlineData(3857)]
    [InlineData(4326)]
    public async Task One_text_names_the_CRS_of_an_SRID(int srid)
    {
        var id = GuardMembers.CrsIdOf(srid);

        Assert.Equal($"EPSG:{srid}", id);
        Assert.Equal(id, new ClosedFormProjection().Resolve(id).Id);
        await CreateAsync($"geom geometry(Point, {srid})", $"'SRID={srid};POINT(1 1)'", $"'SRID={srid};POINT(2 2)'");
        await using var sources = ReaderDatabase.Sources();
        Assert.Equal(id, (await sources.Get("city").InspectAsync(Named("named"), Ct)).Crs.Id);
    }

    /// <summary>
    /// The two errors that already said "the table has changed" name the layer too, and keep their text and cause: a
    /// table dropped before a source that never saw it reads it, and a condition of the layer that no longer fits.
    /// </summary>
    [Fact]
    public async Task The_errors_that_already_said_the_table_has_changed_name_the_layer()
    {
        var layer = await DroppedColumnTests.CreateAsync("state", false, isFilter: true);
        await using var known = await Asked.StartAsync(layer);

        await DroppedColumnTests.DropAsync("state");
        await using (var fresh = known.WithNewSource())
        {
            await AssertNamesTheLayerAsync(fresh);
        }

        await ReaderDatabase.RunAsync("DROP TABLE reader_tests.dropped");
        await using (var fresh = known.WithNewSource())
        {
            await AssertNamesTheLayerAsync(fresh);
        }

        static async Task AssertNamesTheLayerAsync(Asked fresh)
        {
            foreach (var query in new[] { fresh.Map(Layers.Everything), fresh.Page() })
            {
                var error = await fresh.FailsAsync(ErrorKind.SourceUnavailable, query);
                Assert.Equal(
                    "Source city, layer layer: the table has changed since the configuration was loaded. "
                        + "Ask the operator to check it.",
                    error.Message
                );
                Assert.NotNull(error.InnerException);
                Assert.Equal("layer", error.StaleLayer);
            }
        }
    }

    [Fact]
    public async Task An_inspection_error_never_names_a_stale_layer()
    {
        await InSrid4326Async();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");

        foreach (
            var layer in new[]
            {
                Named("misfit", properties: ["extra"]),
                Layers.Layer("reader_tests.no_such_table") with
                {
                    Name = "missing",
                },
                Named("wrong", srid: 3857) with
                {
                    Geometry = "shape",
                },
            }
        )
        {
            var error = await Assert.ThrowsAsync<MapvoltException>(async () => await source.InspectAsync(layer, Ct));
            Assert.Null(error.StaleLayer);
        }
    }

    /// <summary>
    /// A refused read gives back its connection and its memory. With a pool of two, six refused reads in a row would
    /// otherwise wait for a connection until the deadline, and the read with fitting facts after them too.
    /// </summary>
    [Fact]
    public async Task Refused_reads_keep_no_connection_and_no_memory()
    {
        await InSrid4326Async();
        var limits = new PostGisLimits { MaxConnections = 2, Deadline = TimeSpan.FromSeconds(2) };
        await using var sources = ReaderDatabase.Sources(limits: limits);
        var source = sources.Get("city");
        var layer = Named("pooled");
        var old = await source.InspectAsync(layer, Ct);
        await InSrid3857Async();
        var now = await source.InspectAsync(layer, Ct);

        for (var i = 0; i < 3 * limits.MaxConnections; i += Purposes.Length)
        {
            var lease = new AuditedLease();
            await AssertRefusedAsync(source, layer, old, lease);
            lease.Dispose();
            Assert.Equal(0, lease.Blocks);
            Assert.Empty(lease.Mistakes);
        }

        Assert.Equal(2, await RowsAsync(source, layer, now));
    }
}
