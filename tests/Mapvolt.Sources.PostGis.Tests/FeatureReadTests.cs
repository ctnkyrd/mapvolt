using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Which rows are features, what becomes of their shapes, and what a chunk may hold.</summary>
public sealed class FeatureReadTests
{
    private const int ChunkBytes = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<LayerDefinition> CreateAsync(string columns, string rows, RowFilter? filter = null)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.things;
            CREATE TABLE reader_tests.things (id int PRIMARY KEY, {columns});
            INSERT INTO reader_tests.things {rows};
            """
        );
        return Layers.Layer("reader_tests.things", filter: filter);
    }

    /// <summary>The number is asked with the same conditions, and it is the number of the rows that come.</summary>
    private static async Task<Features.Answer> ReadAndCountAsync(
        LayerDefinition layer,
        Box? box = null,
        RowFilter? filter = null
    )
    {
        var answer = await Features.ReadAsync(layer, [], count: 100_000, box: box, filter: filter);
        Assert.Equal($"{answer.Rows.Count}", await Features.CountAsync(layer, box, filter));
        return answer;
    }

    [Fact]
    public async Task A_row_without_a_geometry_is_a_feature_but_lies_in_no_box()
    {
        var layer = await CreateAsync(
            "geom geometry(Point, 3857)",
            "VALUES (1, 'SRID=3857;POINT(0.1 -2e7)'), (2, NULL), (3, 'SRID=3857;POINT EMPTY')"
        );

        var all = await ReadAndCountAsync(layer);
        var inBox = await ReadAndCountAsync(layer, Layers.Everything);

        Assert.Equal(["1", "2", "3"], all.Column(0));
        Assert.Equal([0.1, -2e7], all.Rows[0].Xy); // every digit, although this source sends TWKB for maps
        Assert.All(all.Rows.Skip(1), row => Assert.Equal([GeometryKind.Empty], row.Kinds));
        Assert.Equal((0, -1), (all.Skipped, all.FirstSkipped));
        Assert.Equal(["1"], inBox.Column(0));
    }

    /// <summary>An empty table, and a box where nothing lies: one chunk without rows, and the number 0.</summary>
    [Fact]
    public async Task Nothing_to_find_is_an_empty_answer()
    {
        var layer = await CreateAsync("geom geometry(Point, 3857)", "SELECT 1, NULL WHERE false");

        Assert.Equal([(0, 0L)], (await ReadAndCountAsync(layer)).Chunks);
        Assert.Empty((await ReadAndCountAsync(Layers.Layer("reader_tests.roads"), new Box(-9, -9, -8, -8))).Rows);
    }

    /// <summary>The filter of the layer holds for every request. The expected rows come from a statement of our own.</summary>
    [Fact]
    public async Task The_filter_of_the_layer_the_one_of_the_request_and_the_box_hold_together()
    {
        var layer = Layers.Layer("reader_tests.roads", filter: new AnyOf("class", ["motorway", "primary", "footway"]));
        var asked = new Compare("lanes", CompareOperator.GreaterOrEqual, 3L);

        var answer = await ReadAndCountAsync(layer, new Box(1000, 1000, 4000, 4000), asked);

        var expected = await ReaderDatabase.ListAsync<string>(
            """
            SELECT r.id::text FROM reader_tests.roads r WHERE class IN ('motorway', 'primary', 'footway') AND lanes >= 3
              AND geom && ST_MakeEnvelope(1000, 1000, 4000, 4000) ORDER BY r.id
            """
        );
        Assert.InRange(expected.Count, 100, 4000);
        Assert.Equal(expected, answer.Column(0));
    }

    /// <summary>
    /// Surfaces and numbers that cannot be right end a request with the id of the feature, so the reader says which row
    /// it is. A NULL is none of them.
    /// </summary>
    [Theory]
    [InlineData("'LINESTRING(0 0, NaN 1)'")]
    [InlineData("ST_MakePoint(1, 'Infinity')")]
    [InlineData("ST_MakePoint(1000000001, 0)")]
    [InlineData("'TIN(((0 0, 1 1, 1 0, 0 0)))'")]
    [InlineData("'TRIANGLE((0 0, 1 1, 1 0, 0 0))'")]
    [InlineData("'POLYHEDRALSURFACE(((0 0, 1 1, 1 0, 0 0)))'")]
    [InlineData("'GEOMETRYCOLLECTION(POINT(5 6), TIN(((0 0, 1 1, 1 0, 0 0))))'")]
    [InlineData("'GEOMETRYCOLLECTION(POINT(5 6), GEOMETRYCOLLECTION(TRIANGLE((0 0, 1 1, 1 0, 0 0))))'")]
    public async Task The_first_row_that_cannot_be_written_is_named(string bad)
    {
        var layer = await CreateAsync(
            "geom geometry(Geometry, 3857)",
            $"""
            SELECT i, CASE WHEN i IN (1103, 1105) THEN ST_SetSRID({bad}::geometry, 3857) WHEN i % 2 = 0 THEN NULL
                           ELSE ST_SetSRID(ST_MakePoint(i, i), 3857) END FROM generate_series(1, 1200) i
            """
        );

        var answer = await Features.ReadAsync(layer, [], count: 1200);

        Assert.Equal(1200, answer.Rows.Count);
        Assert.Equal(2, answer.Skipped);
        Assert.Equal("1103", answer.Rows[answer.FirstSkipped].Values[0]);
        Assert.Equal(["1103", "1105"], answer.Rows.Where(row => row.Kinds.Length == 0).Select(row => row.Values[0]));
        Assert.Equal(600, answer.Rows.Count(row => row.Kinds is [GeometryKind.Empty]));
    }

    [Fact]
    public async Task The_parts_of_a_mixed_collection_belong_to_one_row()
    {
        var layer = await CreateAsync(
            "geom geometry",
            "VALUES (1, 'SRID=3857;GEOMETRYCOLLECTION(LINESTRING(1 2, 3 4), POINT(5 6))'), (2, 'SRID=3857;POINT(7 8)')"
        );

        var answer = await ReadAndCountAsync(layer);

        Assert.Equal([GeometryKind.Point, GeometryKind.Line], answer.Rows[0].Kinds);
        Assert.Equal([5, 6, 1, 2, 3, 4], answer.Rows[0].Xy);
        Assert.Equal([7, 8], answer.Rows[1].Xy);
    }

    /// <summary>The faces of a polyhedral surface in a collection arrive as polygons, so nothing of it is lost.</summary>
    [Fact]
    public async Task A_collection_that_loses_nothing_is_read()
    {
        var layer = await CreateAsync(
            "geom geometry",
            """
            VALUES (1, 'SRID=3857;GEOMETRYCOLLECTION(POINT(5 6), POLYHEDRALSURFACE(((0 0, 1 1, 1 0, 0 0)), ((0 0, 2 2, 2 0, 0 0))))'),
                   (2, 'SRID=3857;GEOMETRYCOLLECTION EMPTY')
            """
        );

        var answer = await ReadAndCountAsync(layer);

        Assert.Equal((0, -1), (answer.Skipped, answer.FirstSkipped));
        Assert.Equal([GeometryKind.Point, GeometryKind.Polygon], answer.Rows[0].Kinds);
        Assert.Equal(2 * (1 + 4 + 4), answer.Rows[0].Xy.Length);
        Assert.Equal([GeometryKind.Empty], answer.Rows[1].Kinds);
    }

    /// <summary>
    /// 250,000 letters of two bytes in each of 20 rows, and one value that is larger than a chunk. A chunk holds at
    /// most 1 MB, or one row that is larger.
    /// </summary>
    [Fact]
    public async Task Long_texts_count_for_the_size_of_a_chunk()
    {
        var layer = await CreateAsync(
            "note text, name text, geom geometry(Point, 3857)",
            "SELECT i, repeat('ğ', CASE WHEN i = 7 THEN 1500000 ELSE 125000 END), 'n' || i, NULL FROM generate_series(1, 20) i"
        );

        var answer = await Features.ReadAsync(layer, ["note", "name"]);

        Assert.Equal(
            Enumerable.Range(1, 20).Select(i => $"{i} n{i}"),
            answer.Rows.Select(r => $"{r.Values[0]} {r.Values[2]}")
        );
        for (var i = 1; i <= 20; i++)
        {
            Assert.True(
                answer.Rows[i - 1].Values[1] == new string('ğ', i == 7 ? 1_500_000 : 125_000),
                $"text of row {i}"
            );
        }

        Assert.All(answer.Chunks, chunk =>
            Assert.True(chunk.Count == 1 || chunk.Bytes <= ChunkBytes, $"{chunk.Count} rows, {chunk.Bytes} bytes")
        );
        Assert.Contains(answer.Chunks, chunk => chunk.Count > 1);
    }

    /// <summary>The client went away after the first chunk: nothing stays rented, and the only connection works again.</summary>
    [Fact]
    public async Task Leaving_after_the_first_chunk_leaves_nothing_behind()
    {
        await using var sources = ReaderDatabase.Sources(limits: new PostGisLimits { MaxConnections = 1 });
        var source = sources.Get("city");
        var layer = Layers.Layer("reader_tests.roads");
        var query = Features.Page(layer, await source.InspectAsync(layer, Ct), ["class"], count: 5000);
        using var lease = new TestLease();

        for (var round = 0; round < 3; round++)
        {
            await foreach (var chunk in source.ReadAsync([query], lease, Ct))
            {
                chunk.Dispose();
                break;
            }

            Assert.Equal(0, lease.Blocks);
        }

        Assert.Equal(5000, (await Features.ReadAsync(source, query)).Rows.Count);
    }

    /// <summary>The advice for a map is to zoom in. Nobody can do that with a page of features.</summary>
    [Fact]
    public async Task A_page_that_takes_too_long_has_a_text_of_its_own()
    {
        TestDatabase.ConnectionString();
        await using var sources = ReaderDatabase.Sources(
            limits: new PostGisLimits { Deadline = TimeSpan.FromSeconds(1) }
        );
        var source = sources.Get("city");
        var layer = Layers.Layer("reader_tests.slow", key: ["id"], extent: new Box(0, 0, 1, 1));
        await using var patient = ReaderDatabase.Sources();
        var facts = await patient.Get("city").InspectAsync(layer, Ct);

        foreach (var query in new[] { Features.Page(layer, facts, []), Features.Count(layer, facts) })
        {
            var error = await Assert.ThrowsAsync<MapvoltException>(() => Features.ReadAsync(source, query));
            Assert.Equal(ErrorKind.Busy, error.Kind);
            Assert.Contains("did not end within 1 s", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("Zoom", error.Message, StringComparison.OrdinalIgnoreCase);
        }
    }
}

/// <summary>The same with rights on single columns: what the inspection offers can be read.</summary>
public sealed class FeatureRightsTests : IAsyncLifetime
{
    public ValueTask InitializeAsync() => RightsSchema.CreateAsync();

    public ValueTask DisposeAsync() => RightsSchema.DropAsync();

    [Fact]
    public async Task A_page_and_the_number_need_no_right_on_a_column_that_is_not_published()
    {
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(
            $"{RightsSchema.Berths} GRANT SELECT (berth_no, label, geom) ON berths TO {RightsSchema.Reader};"
        );
        await using var sources = RightsSchema.Sources();
        var source = sources.Get("city");
        var layer = RightsSchema.Layer() with { Properties = null };
        var facts = await source.InspectAsync(layer, TestContext.Current.CancellationToken);

        var page = Features.Page(layer, facts, [.. facts.Columns.Select(c => c.Name)]);
        var answer = await Features.ReadAsync(source, page);
        var number = await Features.ReadAsync(source, Features.Count(layer, facts));

        Assert.Equal(["1", "1", "b1"], answer.Rows[0].Values);
        Assert.Equal(10, answer.Rows.Count);
        Assert.Equal(["10"], Assert.Single(number.Rows).Values);
    }
}
