using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The extent of a partitioned table with statistics. If its parent has a GiST index with the geometry, PostGIS cannot
/// estimate the extent: the index of a parent has no file. The statement ends with an error, and the driver closes the
/// connection. That says nothing about the source, so the inspection ends well without an estimate.
/// </summary>
public sealed class PartitionedExtentTests
{
    private const string OnParent = "CREATE INDEX ON reader_tests.wards USING gist (geom);";
    private const string OnPartitions =
        "CREATE INDEX ON reader_tests.wards_low USING gist (geom); CREATE INDEX ON reader_tests.wards_high USING gist (geom);";

    /// <summary>The first step to an index on a large table without blocking it. Not valid until all partitions have one.</summary>
    private const string OnlyOnParent = "CREATE INDEX ON ONLY reader_tests.wards USING gist (geom);";
    private const string PartOfRows = "CREATE INDEX ON reader_tests.wards USING gist (geom) WHERE id > 5;";
    private const string SecondPlace = """
        ALTER TABLE reader_tests.wards ADD centre geometry(Point, 3857);
        UPDATE reader_tests.wards SET centre = ST_Translate(geom, 100, 0);
        CREATE INDEX ON reader_tests.wards USING gist (centre, geom);
        """;
    private const string Brin = "CREATE INDEX ON reader_tests.wards USING brin (geom);";
    private const int Rows = 10;

    /// <summary>Half the width of the world in EPSG:3857: half the circumference of a sphere with this radius.</summary>
    private const double HalfWorld = Math.PI * 6378137;

    private static readonly LayerDefinition _wards = Layers.Layer("reader_tests.wards", geometry: "geom");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Points from 1 1 to 10 10 in two partitions.</summary>
    private static async Task CreateAsync(string index, int rows = Rows)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.wards;
            CREATE TABLE reader_tests.wards (id int PRIMARY KEY, geom geometry(Point, 3857)) PARTITION BY RANGE (id);
            CREATE TABLE reader_tests.wards_low PARTITION OF reader_tests.wards FOR VALUES FROM (0) TO (6);
            CREATE TABLE reader_tests.wards_high PARTITION OF reader_tests.wards FOR VALUES FROM (6) TO (100);
            INSERT INTO reader_tests.wards SELECT i, ST_SetSRID(ST_MakePoint(i, i), 3857) FROM generate_series(1, {rows}) i;
            {index}
            ANALYZE reader_tests.wards;
            """
        );
    }

    private static void AssertIsAreaOfUse(LayerFacts facts)
    {
        var extent = facts.Extent!.Value;
        Assert.Equal(-HalfWorld, extent.MinX, 1e-6);
        Assert.Equal(-HalfWorld, extent.MinY, 1e-6);
        Assert.Equal(HalfWorld, extent.MaxX, 1e-6);
        Assert.Equal(HalfWorld, extent.MaxY, 1e-6);
        Assert.Contains(
            "The extent of reader_tests.wards is not known, so the area of use of EPSG:3857 is announced. Set extent for this layer.",
            facts.Warnings
        );
    }

    /// <summary>As many rows as the limit allows. Without a valid index there is a warning about the index.</summary>
    [Theory]
    [InlineData(OnParent, 0)]
    [InlineData(OnlyOnParent, 1)]
    [InlineData(OnPartitions, 0)]
    public async Task With_few_rows_the_extent_is_exact_and_the_layer_is_drawn(string index, int warnings)
    {
        await CreateAsync(index);
        await using var sources = ReaderDatabase.Sources(limits: new PostGisLimits { ExactExtentRows = Rows });
        var source = sources.Get("city");

        var facts = await source.InspectAsync(_wards, Ct);
        var answer = await Layers.ReadAsync(source, [Layers.Query(_wards, facts, Layers.Everything)], ct: Ct);

        Assert.Equal(new Box(1, 1, 10, 10), facts.Extent);
        Assert.Equal(Rows, facts.EstimatedRows);
        Assert.Equal(["id"], facts.Key);
        Assert.Equal(warnings, facts.Warnings.Length);
        Assert.Equal(Rows, answer.Rows);
    }

    /// <summary>
    /// One row more than the limit allows, so the estimate is the last hope, and it fails. With one connection: the
    /// next user of the pool must not get the closed one.
    /// </summary>
    [Theory]
    [InlineData(OnParent)]
    [InlineData(OnlyOnParent)]
    [InlineData(PartOfRows)]
    [InlineData(SecondPlace)]
    public async Task With_too_many_rows_the_area_of_use_is_announced_and_the_next_layer_is_inspected(string index)
    {
        await CreateAsync(index);
        await using var sources = ReaderDatabase.Sources(
            limits: new PostGisLimits
            {
                ExactExtentRows = Rows - 1,
                MaxConnections = 1,
                Deadline = TimeSpan.FromSeconds(5),
            }
        );
        var source = sources.Get("city");

        for (var round = 0; round < 3; round++)
        {
            var facts = await source.InspectAsync(_wards, Ct);
            Assert.Equal(Rows, facts.EstimatedRows);
            AssertIsAreaOfUse(facts);
            Assert.Equal(5000, (await source.InspectAsync(Layers.Layer("reader_tests.roads"), Ct)).EstimatedRows);
        }
    }

    [Fact]
    public async Task Without_rows_the_area_of_use_is_announced_with_a_warning()
    {
        await CreateAsync(OnParent, rows: 0);
        await using var sources = ReaderDatabase.Sources();

        var facts = await sources.Get("city").InspectAsync(_wards, Ct);

        Assert.Equal(0, facts.EstimatedRows);
        AssertIsAreaOfUse(facts);
    }

    /// <summary>Here PostGIS has an estimate, and it has to be used: these rows are too many for the exact extent.</summary>
    [Theory]
    [InlineData(OnPartitions)]
    [InlineData(Brin)]
    public async Task With_an_index_that_PostGIS_does_not_ask_the_estimate_is_used(string index)
    {
        await CreateAsync(index);
        await using var sources = ReaderDatabase.Sources(limits: new PostGisLimits { ExactExtentRows = Rows - 1 });

        var facts = await sources.Get("city").InspectAsync(_wards, Ct);

        // The estimate is a little larger than the rows, and the inspection adds 5% on each side.
        var extent = facts.Extent!.Value;
        Assert.InRange(extent.MinX, 0, 0.99);
        Assert.InRange(extent.MaxX, 10.01, 11);
        Assert.Empty(facts.Warnings);
    }
}
