using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// ST_EstimatedExtent of PostGIS 3.7 finds its own type through the search path, which this server pins to
/// pg_catalog. So the one statement that asks for it runs with the schema of PostGIS in its search path, in its own
/// transaction. Every source here is new, so its connections are new ones too: a connection that used PostGIS before
/// proves nothing about the search path.
/// </summary>
public sealed class PinnedEstimateTests : IAsyncLifetime
{
    private const string Schema = "pinned_extent";
    private const int Rows = 10;

    private static readonly LayerDefinition _roads = Layers.Layer($"{ReaderDatabase.Schema}.roads");
    private static readonly LayerDefinition _wards = Layers.Layer($"{Schema}.wards", geometry: "geom");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        TestDatabase.ConnectionString(); // skips the test without a database
        await ReaderDatabase.RunAsync(
            $"""
            DROP SCHEMA IF EXISTS {Schema} CASCADE;
            CREATE SCHEMA {Schema};
            CREATE TABLE {Schema}.wards (id int PRIMARY KEY, geom geometry(Point, 3857)) PARTITION BY RANGE (id);
            CREATE TABLE {Schema}.wards_low PARTITION OF {Schema}.wards FOR VALUES FROM (0) TO (6);
            CREATE TABLE {Schema}.wards_high PARTITION OF {Schema}.wards FOR VALUES FROM (6) TO (100);
            INSERT INTO {Schema}.wards SELECT i, ST_SetSRID(ST_MakePoint(i, i), 3857) FROM generate_series(1, {Rows}) i;
            CREATE INDEX ON {Schema}.wards USING gist (geom);
            ANALYZE {Schema}.wards;
            """
        );
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        }
    }

    /// <summary>A new source whose connections have the search path that the server pins, set by the operator too.</summary>
    private static PostGisSources Pinned(PostGisLimits limits) =>
        ReaderDatabase.Sources(
            limits: limits,
            connection: new NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString())
            {
                Options = "-c search_path=pg_catalog,pg_temp",
            }.ConnectionString
        );

    /// <summary>
    /// Too many rows for the exact extent, so only the estimate can give one. The rows reach from 1 1 to 5010.123
    /// 5005.456, and the inspection adds 5% on each side: about 250 m.
    /// </summary>
    [Fact]
    public async Task An_analysed_table_gets_its_estimated_extent_on_a_new_connection()
    {
        await using var sources = Pinned(new PostGisLimits { ExactExtentRows = Rows });

        var facts = await sources.Get("city").InspectAsync(_roads, Ct);

        var extent = facts.Extent!.Value;
        Assert.InRange(extent.MinX, -260, -240);
        Assert.InRange(extent.MaxX, 5250, 5270);
        Assert.Empty(facts.Warnings);
    }

    /// <summary>
    /// The index of the parent has no file, so PostGIS cannot estimate, and there are too many rows for the exact
    /// extent. The inspection still ends well, and with one connection the next layer and a map are read on it.
    /// </summary>
    [Fact]
    public async Task A_partitioned_table_without_an_estimate_ends_well_and_the_connection_reads_on()
    {
        await using var sources = Pinned(
            new PostGisLimits
            {
                ExactExtentRows = Rows - 1,
                MaxConnections = 1,
                Deadline = TimeSpan.FromSeconds(5),
            }
        );
        var source = sources.Get("city");

        var facts = await source.InspectAsync(_wards, Ct);

        Assert.Null(facts.Extent);
        Assert.Contains(
            $"The extent of {Schema}.wards is not known, so WMS announces the area of use of EPSG:3857 and WFS no box. Set extent for this layer.",
            facts.Warnings
        );
        Assert.Equal(5000, (await source.InspectAsync(_roads, Ct)).EstimatedRows);
        var map = await Layers.ReadAsync(source, [Layers.Query(_wards, facts, Layers.Everything)], ct: Ct);
        Assert.Equal(Rows, map.Rows);
    }
}
