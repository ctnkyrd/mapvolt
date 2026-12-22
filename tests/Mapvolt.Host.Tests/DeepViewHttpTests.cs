using Mapvolt.Testing;
using Npgsql;
using Database = Mapvolt.Host.Tests.ConditionRefusedHttpTests.Database;
using Server = Mapvolt.Host.Tests.ConditionRefusedHttpTests.Server;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The plan of a view with many nested joins is deep. That must not keep the server from becoming ready. The real
/// PostGIS source, the WMS and the health are wired as the host wires them.
/// </summary>
public sealed class DeepViewHttpTests : IAsyncLifetime
{
    private const string Schema = "deep_view_tests";
    private const long RunLock = 7_203_114_017;

    private NpgsqlConnection? _run;

    public async ValueTask InitializeAsync()
    {
        // No pool: closing ends the session and with it the lock that keeps a second run of this test waiting.
        _run = new NpgsqlConnection(TestDatabase.ConnectionString() + ";Pooling=false");
        await _run.OpenAsync();
        await using var wait = new NpgsqlCommand($"SELECT pg_advisory_lock({RunLock})", _run) { CommandTimeout = 0 };
        await wait.ExecuteNonQueryAsync();
        var joins = Enumerable
            .Range(1, 40)
            .Select(i => $"CROSS JOIN LATERAL (SELECT * FROM {Schema}.parcels WHERE id = t{i - 1}.id OFFSET 0) t{i}");
        await Database.RunAsync(
            $"""
            DROP SCHEMA IF EXISTS {Schema} CASCADE; CREATE SCHEMA {Schema};
            CREATE TABLE {Schema}.parcels (id int PRIMARY KEY, geom geometry(Polygon, 3857));
            INSERT INTO {Schema}.parcels VALUES (1, ST_MakeEnvelope(0, 0, 1000, 1000, 3857));
            CREATE VIEW {Schema}.deep AS SELECT t40.* FROM {Schema}.parcels t0 {string.Join(' ', joins)};
            """
        );
    }

    public async ValueTask DisposeAsync()
    {
        if (_run is not null)
        {
            await Database.RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE");
            await _run.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_view_with_40_nested_joins_does_not_keep_the_server_from_being_ready()
    {
        await using var host = await Server.StartAsync(
            $$"""
            version: 1
            sources:
              city: { type: postgis, connection: "env:{{TestDatabase.Variable}}" }
            layers:
              parcels: { source: city, table: {{Schema}}.parcels }
              deep: { source: city, table: {{Schema}}.deep, key: id }
            """
        );

        Assert.Equal("""{"status":"ready"}""", (await host.GetAsync("/health/ready")).Text);
        foreach (var layer in new[] { "parcels", "deep" })
        {
            var map = await host.GetAsync(
                $"/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS={layer}&STYLES=&CRS=EPSG:3857"
                    + "&BBOX=100,100,900,900&WIDTH=64&HEIGHT=64&FORMAT=image/png"
            );
            Assert.True(map.Status == 200, $"{layer}: {map}");
            using var picture = SkiaSharp.SKBitmap.Decode(map.Bytes);
            Assert.True(picture.GetPixel(32, 32).Alpha == 255, $"{layer} is not drawn.");
        }
    }
}
