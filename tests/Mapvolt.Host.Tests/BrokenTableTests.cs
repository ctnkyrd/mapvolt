using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Projection;
using Mapvolt.Sources.PostGis;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Host.Tests;

/// <summary>
/// Tables that fail beside healthy ones of the same source, with the real PostGIS source. A round asks in an order that
/// is new each time. With as many broken tables as healthy ones, one broken table is asked before the last healthy one
/// in practically every order.
/// </summary>
public sealed class BrokenTableTests : IAsyncLifetime
{
    private const string Schema = "broken_table_tests";
    private const long RunLock = 7_203_114_021;
    private const int Pairs = 20;

    private static readonly string[] _good = [.. Enumerable.Range(1, Pairs).Select(i => $"good{i}")];
    private static readonly string[] _bad = [.. Enumerable.Range(1, Pairs).Select(i => $"bad{i}")];

    private readonly NpgsqlConnection _run = new($"{TestDatabase.ConnectionString()};Pooling=false");

    public async ValueTask InitializeAsync()
    {
        await _run.OpenAsync();
        await RunAsync($"SELECT pg_advisory_lock({RunLock})");
        await RunAsync(
            $"DROP SCHEMA IF EXISTS {Schema} CASCADE; CREATE SCHEMA {Schema}; SET search_path = {Schema}, public;"
                + string.Concat(
                    _good.Select(t => $"CREATE TABLE {t} (id int PRIMARY KEY, geom geometry(Point, 3857));")
                )
                + string.Concat(
                    _bad.Select(t =>
                        $"CREATE VIEW {t} AS SELECT i AS id, 'SRID=3857;POINT(1 1)'::geometry(Point, 3857) AS geom "
                        + "FROM generate_series(1, 3) i WHERE 1 / (i - i) = 1;"
                    )
                )
        );
    }

    public async ValueTask DisposeAsync()
    {
        await RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE"); // the end of the session opens the lock
        await _run.DisposeAsync();
    }

    [Fact]
    public async Task The_first_round_draws_every_healthy_layer_whatever_its_order()
    {
        var text =
            $"version: 1\nsources:\n  city: {{ type: postgis, connection: \"env:{TestDatabase.Variable}\" }}\nlayers:\n"
            + string.Concat(
                _good.Concat(_bad).Select(t => $"  {t}: {{ source: city, table: {Schema}.{t}, key: id }}\n")
            );
        var document = ConfigurationDocument.Parse(text).Document!;
        var (systems, limits) = (new ClosedFormProjection(), PostGisLimits.From(document.Server.Limits));
        await using var sources = new PostGisSources(document.Sources, ConnectionReference.Resolve, systems, limits);
        var ct = TestContext.Current.CancellationToken;

        var round = await SnapshotCompiler.CompileActiveAsync(document, 1, sources, systems, ct);

        Assert.Equal(_good, round.Snapshot.InOrder.Select(l => l.Definition.Name));
        Assert.Equal(_bad, round.Unchecked); // asked again in the next round
        Assert.Empty(round.Misfits); // the error may pass
        Assert.Equal(
            $"sources.city: {Pairs} layers are unavailable. Source city, layer bad1: the database reported error 22012 when "
                + "the server read its table. The PostgreSQL log has the message. 19 more layers have the same error: "
                + $"{string.Join(", ", _bad[1..11])} and 9 others. The server tries again by itself.",
            Assert.Single(round.Warnings, w => w.Path == "sources.city").Message
        );
        Assert.All(round.Snapshot.Unavailable, l =>
            Assert.Equal("Its table in source city cannot be read at the moment.", l.Reason)
        );
    }

    private async Task RunAsync(string sql)
    {
        await using var command = new NpgsqlCommand(sql, _run) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync();
    }
}
