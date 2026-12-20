using System.Xml.Linq;
using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Mapvolt.Engine;
using Mapvolt.Projection;
using Mapvolt.Protocols.Wms;
using Mapvolt.Render;
using Mapvolt.Sources.PostGis;
using Mapvolt.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A style condition that the configuration accepts but the PostGIS source cannot build: ordering on an enum. The table
/// has not changed, so inspecting the layer again would find the same facts. Each map is 503 and writes a warning with
/// the reason, the source counts as doubtful until the loop has asked it, and the layer is not inspected again. The
/// real PostGIS source, the WMS and the health are wired as the host wires them, with the loop on a clock that the
/// test moves.
/// </summary>
public sealed class ConditionRefusedHttpTests : IClassFixture<ConditionRefusedHttpTests.Database>
{
    private const string Schema = "condition_refused_tests";

    private const string Changed =
        "Source city, layer parcels: the table has changed since the configuration was loaded. "
        + "Ask the operator to check it.";

    private const string Document = $$"""
        version: 1
        limits: { deadline: 3s }
        sources:
          city: { type: postgis, connection: "env:{{TestDatabase.Variable}}" }
        layers:
          parcels: { source: city, table: {{Schema}}.parcels, styles: { default: { rules: [ { when: { kind: { gt: a } }, fill: "#1040c0" } ] } } }
        """;

    private const string Inside =
        "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=parcels&STYLES=&CRS=EPSG:3857"
        + "&BBOX=3640000,4844000,3651000,4858000&WIDTH=64&HEIGHT=64&FORMAT=image/png";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_style_condition_the_source_cannot_build_is_a_doubt_of_the_source_and_not_a_stale_layer()
    {
        await Database.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Schema}.parcels; DROP TYPE IF EXISTS {Schema}.kind;
            CREATE TYPE {Schema}.kind AS ENUM ('a', 'b');
            CREATE TABLE {Schema}.parcels (id int PRIMARY KEY, kind {Schema}.kind, geom geometry(Polygon, 4326));
            INSERT INTO {Schema}.parcels VALUES
              (1, 'b', 'SRID=4326;POLYGON((32 39.5, 32.75 39.5, 32.75 40.5, 32 40.5, 32 39.5))'),
              (2, 'b', 'SRID=4326;POLYGON((32.75 39.5, 33.5 39.5, 33.5 40.5, 32.75 40.5, 32.75 39.5))');
            """
        );
        await using var host = await Server.StartAsync();
        var before = host.State.Current;

        for (var cycle = 0; cycle < 4; cycle++)
        {
            var map = await host.GetAsync(Inside);
            Assert.True(map.Status == 503, $"GetMap {cycle}: {map}");
            Assert.Equal(["5"], map.Values("Retry-After"));
            Assert.Equal(["no-store"], map.Values("Cache-Control"));
            var exception = XDocument
                .Parse(map.Text)
                .Root!.Elements()
                .Single(e => e.Name.LocalName == "ServiceException");
            Assert.StartsWith(Changed, exception.Value.Trim(), StringComparison.Ordinal);

            // The round that asks the source needs the clock, so it has not run yet.
            var health = await host.GetAsync("/health/ready");
            Assert.Equal((200, """{"status":"degraded","sources":["city"]}"""), (health.Status, health.Text));

            // After the round the health is ready again, until the next map; that is accepted, and not checked.
            await LoopRig.UntilAsync(
                () =>
                {
                    if (
                        !host.State.Works("city")
                        && host.Clock.Waits.Any(w => w > TimeSpan.Zero && w <= SnapshotLoader.RetryEvery)
                    )
                    {
                        host.Clock.Advance(SnapshotLoader.RetryEvery);
                    }
                    return host.State.Works("city");
                },
                $"the round after GetMap {cycle} asks city"
            );
        }

        var lines = host.Log.Lines;
        Assert.DoesNotContain(lines, l =>
            l.Text.Contains("no longer fits what was known of its table", StringComparison.Ordinal)
        );
        var warnings = lines
            .Where(l => l.Level == LogLevel.Warning && l.Category == "Mapvolt.Protocols.Wms.WmsHandler")
            .ToArray();
        Assert.Equal(4, warnings.Length);
        Assert.All(warnings, w =>
            Assert.Contains(Chain(w.Error), m => m.StartsWith("A condition is not valid: ", StringComparison.Ordinal))
        );
        Assert.Same(before, host.State.Current);
    }

    private static IEnumerable<string> Chain(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
        {
            yield return error.Message;
        }
    }

    internal sealed record Answer(int Status, ILookup<string, string> Headers, byte[] Bytes)
    {
        public string Text => System.Text.Encoding.UTF8.GetString(Bytes);

        public string[] Values(string header) => [.. Headers[header]];

        public override string ToString() => $"{Status}: {(Status == 200 ? $"{Bytes.Length} bytes" : Text)}";
    }

    /// <summary>The schema of these tests, made before the first and dropped after the last.</summary>
    public sealed class Database : IAsyncLifetime
    {
        private const long RunLock = 7_203_114_014;

        private NpgsqlConnection? _run;

        public async ValueTask InitializeAsync()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
            {
                return; // every test skips
            }

            // No pool: closing ends the session and with it the lock that keeps a second run of these tests waiting.
            _run = new NpgsqlConnection(TestDatabase.ConnectionString() + ";Pooling=false");
            await _run.OpenAsync();
            await using var wait = new NpgsqlCommand($"SELECT pg_advisory_lock({RunLock})", _run)
            {
                CommandTimeout = 0,
            };
            await wait.ExecuteNonQueryAsync();
            await RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE; CREATE SCHEMA {Schema};");
        }

        public async ValueTask DisposeAsync()
        {
            if (_run is not null)
            {
                await RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE");
                await _run.DisposeAsync();
            }
        }

        public static async Task RunAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(TestDatabase.ConnectionString());
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 60 };
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class Server : IAsyncDisposable
    {
        private readonly ConfigurationDocument _document = ConfigurationDocument.Parse(Document).Document!;
        private readonly ClosedFormProjection _projection = new();
        private PostGisSources? _postgres;
        private SnapshotLoader? _loader;
        private WebApplication? _app;
        private HttpClient? _client;

        public ManualClock Clock { get; } = new();
        public ServerState State { get; } = new();
        public CapturedLog Log { get; } = new();

        public static async Task<Server> StartAsync()
        {
            TestDatabase.ConnectionString(); // skips without a database
            var host = new Server();
            var document = host._document;
            host._postgres = new PostGisSources(
                document.Sources,
                ConnectionReference.Resolve,
                host._projection,
                PostGisLimits.From(document.Server.Limits)
            );
            var observed = new ObservedSources(host._postgres, host.State, TimeSpan.FromSeconds(1.5), host.Clock);
            var budget = new MemoryBudget();
            var builder = WebApplication.CreateSlimBuilder(
                new WebApplicationOptions { EnvironmentName = Environments.Production }
            );
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Logging.AddFilter("Microsoft", LogLevel.Warning).AddFilter("System", LogLevel.Warning);
            builder.Logging.AddProvider(host.Log);
            builder.Services.AddSingleton<ISnapshotProvider>(host.State);
            builder.Services.AddSingleton<IProjection>(host._projection);
            builder.Services.AddSingleton<IMapRenderer>(
                new MapRenderer(
                    observed,
                    host._projection,
                    new SkiaRasterizer(),
                    new PngEncoder(),
                    budget,
                    new CpuSlots()
                )
            );
            var app = builder.Build();
            Health.Map(app, host.State);
            app.MapWms(new WmsOptions { PictureSide = s => budget.PictureSideFor(s.Server.Limits) });
            host._app = app;
            host._loader = new SnapshotLoader(
                document,
                "m.yaml",
                observed,
                host._projection,
                host.State,
                new Outcome(),
                Secrets.None,
                app.Lifetime,
                app.Services.GetRequiredService<ILoggerFactory>().CreateLogger<SnapshotLoader>(),
                TextWriter.Null,
                SnapshotLoader.RetryEvery,
                host.Clock
            );
            await host._loader.StartAsync(Ct);
            await app.StartAsync(Ct);
            host._client = new HttpClient
            {
                BaseAddress = new Uri(app.Urls.Single()),
                Timeout = TimeSpan.FromSeconds(30),
            };
            // The clock stays at 0 s until the test moves it, so the first round ends at 0 s.
            await LoopRig.UntilAsync(() => host.State.IsReady, "the first round");
            return host;
        }

        public async Task<Answer> GetAsync(string target)
        {
            using var response = await _client!.GetAsync(target, Ct);
            var headers = response
                .Headers.Concat(response.Content.Headers)
                .SelectMany(h => h.Value.Select(v => (h.Key, Value: v)))
                .ToLookup(h => h.Key, h => h.Value, StringComparer.OrdinalIgnoreCase);
            return new((int)response.StatusCode, headers, await response.Content.ReadAsByteArrayAsync(Ct));
        }

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            if (_loader is not null)
            {
                await _loader.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
            }
            if (_app is not null)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await _app.StopAsync(limit.Token);
                await _app.DisposeAsync();
            }
            if (_postgres is not null)
            {
                await _postgres.DisposeAsync();
            }
        }
    }
}
