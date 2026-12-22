using System.Diagnostics;
using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>Criterion 13: one connection for all layers of a map, and the spatial index.</summary>
[Trait("Criterion", "13")]
public sealed class Criterion13_DatabaseTests(TestDatabase database)
{
    private static readonly string Layers = """
          a: { source: city, table: mapvolt_acceptance.compass, styles: { default: { rules: [ { fill: "#d02010" } ] } } }
          b: { source: city, table: mapvolt_acceptance.stack, styles: { default: { rules: [ { fill: "#20a040" } ] } } }
          c: { source: city, table: mapvolt_acceptance.swatches, styles: { default: { rules: [ { fill: "#1040c0" } ] } } }
          d: { source: city, table: mapvolt_acceptance.compass_degrees, styles: { default: { rules: [ { fill: "#909090" } ] } } }
          points: { source: city, table: mapvolt_acceptance.many_points, styles: { default: { rules: [
            { symbol: { shape: square, size: 4, fill: "#d02010" } } ] } } }
        """;

    /// <summary>
    /// The connections run through a relay that counts which of them carried a question. The first map may open
    /// connections; the second one shows the steady state.
    /// </summary>
    [Fact]
    public async Task All_layers_of_a_map_are_read_over_one_connection()
    {
        await using var relay = DatabaseRelay.Opened(database);
        await using var server = await TestServer.StartAsync(Documents.WithLayers(Layers, variable: relay.Variable));
        var query = MapQuery.Of("a", "b", "c", "d");

        foreach (var _ in Enumerable.Range(0, 2))
        {
            var before = relay.Sent();

            var map = await server.GetMapAsync(query);

            Assert.Equal(Pixel.Of("#909090"), map[60, 36]); // d, the last layer
            Assert.Equal(Pixel.Of("#1040c0"), map[16, 16]); // c, square 0
            Assert.Equal(1, relay.UsedSince(before));
        }
    }

    /// <summary>
    /// The box of 256 units holds 9 of 50,000 points. PostgreSQL counts the scans of the index. A session hands in its
    /// numbers at the latest when it ends, so the server is stopped before they are read.
    /// </summary>
    [Fact]
    public async Task The_query_uses_the_spatial_index()
    {
        const string Scans =
            "select idx_scan from pg_stat_user_indexes "
            + "where schemaname = 'mapvolt_acceptance' and indexrelname = 'many_points_geom_idx'";
        var before = await database.ReadAsync<long>(Scans);
        await using (var server = await TestServer.StartAsync(Documents.WithLayers(Layers)))
        {
            // Point (100, 50) lies at 3610050 4805050: 50 pixels from the left, 206 from the top.
            var map = await server.GetMapAsync(MapQuery.Of("points").Box(3610000, 4805000, 3610256, 4805256));
            Assert.Equal(Pixel.Of("#d02010"), map[50, 206]);
        }

        var watch = Stopwatch.StartNew();
        while (await database.ReadAsync<long>(Scans) == before)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), "The map was drawn without the index.");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>The log of the program has the command, before the server is ready.</summary>
    [Fact]
    public async Task A_table_without_a_spatial_index_is_a_line_of_the_log()
    {
        _ = database.ConnectionString;
        await using var server = await GuardedServer.StartAsync(Documents.WithLayers(Layers), TimeSpan.FromSeconds(20));

        const string Warning =
            " warn  Host.SnapshotLoader: Configuration: layers.c: No spatial index on \"mapvolt_acceptance\".\"swatches\": "
            + "every map reads the whole table. Run CREATE INDEX ON \"mapvolt_acceptance\".\"swatches\" USING gist (\"geom\").\n";
        Assert.Contains(Warning, server.Log.Split("Configuration loaded")[0], StringComparison.Ordinal);
        Assert.DoesNotContain("many_points\": every map reads", server.Log, StringComparison.Ordinal);
    }
}
