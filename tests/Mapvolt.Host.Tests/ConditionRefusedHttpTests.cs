using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Mapvolt.Engine;
using Mapvolt.Projection;
using Mapvolt.Protocols.Wfs;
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
/// A style condition that the PostGIS source cannot build: ordering on an enum. The source refuses it when it inspects
/// the layer, so the server does not start with it, and no map is ever refused because of it. If the column becomes an
/// enum after the start, one map is refused as stale, the loop inspects the layer again, and the layer is switched off
/// with one warning. The real PostGIS source, the WMS and the health are wired as the host wires them, with the loop on
/// a clock that the test moves.
/// </summary>
public sealed class ConditionRefusedHttpTests : IClassFixture<ConditionRefusedHttpTests.Database>
{
    private const string Schema = "condition_refused_tests";

    private const string Changed =
        "Source city, layer parcels: the table has changed since the configuration was loaded. "
        + "Ask the operator to check it.";

    private const string Off =
        "Layer parcels cannot be drawn now, so no map was drawn. It does not fit its table any more; the operator has "
        + "to check it. Try again later, or ask without this layer.";

    /// <summary>The error of the document, at the name of the layer on line 6.</summary>
    private const string Refused =
        "m.yaml:6:3: layers.parcels: Layer parcels, style default, rule 1: A condition is not valid: column kind (kind) "
        + "has no order, so it can only be equal or not equal, or one of a list.";

    private const string Ordered = """{ when: { kind: { gt: a } }, fill: "#1040c0" }""";

    private static string Document(string rules) => $$"""
        version: 1
        limits: { deadline: 3s }
        sources:
          city: { type: postgis, connection: "env:{{TestDatabase.Variable}}" }
        layers:
          parcels: { source: city, table: {{Schema}}.parcels, styles: { default: { rules: [ {{rules}} ] } } }
        """;

    private const string Inside =
        "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=parcels&STYLES=&CRS=EPSG:3857"
        + "&BBOX=3640000,4844000,3651000,4858000&WIDTH=64&HEIGHT=64&FORMAT=image/png";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Two squares side by side that cover the map: kind 'a' in the west, 'b' in the east.</summary>
    private static Task CreateAsync(string kind) =>
        Database.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Schema}.parcels; DROP TYPE IF EXISTS {Schema}.kind;
            CREATE TYPE {Schema}.kind AS ENUM ('a', 'b');
            CREATE TABLE {Schema}.parcels (id int PRIMARY KEY, kind {kind}, geom geometry(Polygon, 4326));
            INSERT INTO {Schema}.parcels VALUES
              (1, 'a', 'SRID=4326;POLYGON((32 39.5, 32.75 39.5, 32.75 40.5, 32 40.5, 32 39.5))'),
              (2, 'b', 'SRID=4326;POLYGON((32.75 39.5, 33.5 39.5, 33.5 40.5, 32.75 40.5, 32.75 39.5))');
            """
        );

    /// <summary>A pixel in each square is painted: the map is no empty picture.</summary>
    private static void AssertDrawn(Answer map)
    {
        Assert.True(map.Status == 200, $"GetMap: {map}");
        using var picture = SkiaSharp.SKBitmap.Decode(map.Bytes);
        Assert.Equal((255, 255), (picture.GetPixel(10, 32).Alpha, picture.GetPixel(54, 32).Alpha));
    }

    private static void AssertOff(Answer map)
    {
        Assert.True(map.Status == 503, $"GetMap of a layer that is off: {map}");
        Assert.Equal(Off, ServiceException(map.Text));
    }

    private static string ServiceException(string xml) =>
        XDocument.Parse(xml).Root!.Elements().Single(e => e.Name.LocalName == "ServiceException").Value.Trim();

    [Fact]
    public async Task A_style_condition_the_source_cannot_build_stops_the_start_and_no_map_is_drawn()
    {
        await CreateAsync($"{Schema}.kind");
        await using var host = await Server.StartAsync(Document(Ordered), ready: false);

        await LoopRig.UntilAsync(() => host.Stopping || host.State.IsReady, "the end of the first round");
        Assert.True(host.Stopping, "The server became ready with a condition that its source cannot build.");

        Assert.Equal([Refused], host.ErrorLines);
        Assert.Single(host.Log.Lines, l =>
            l.Level == LogLevel.Critical
            && l.Text == "The configuration does not fit the database: 1 error, listed on the error stream. Stopping."
        );
        Assert.Equal(1, host.ExitCode);
        Assert.Null(host.State.Current);
        var map = await host.GetAsync(Inside);
        Assert.True(map.Status == 503, $"GetMap after the refused start: {map}");
        Assert.False(host.State.IsReady);
    }

    [Fact]
    public async Task A_column_that_becomes_an_enum_after_the_start_is_stale_once_and_then_the_layer_is_off()
    {
        await CreateAsync("text");
        await using var host = await Server.StartAsync(Document(Ordered));
        AssertDrawn(await host.GetAsync(Inside));

        await Database.RunAsync(
            $"ALTER TABLE {Schema}.parcels ALTER COLUMN kind TYPE {Schema}.kind USING kind::{Schema}.kind"
        );
        await host.InspectInnerAsync("parcels");
        var mark = host.Log.Lines.Length;
        var stale = await host.GetAsync(Inside);
        Assert.True(stale.Status == 503, $"GetMap after the column changed: {stale}");
        Assert.Equal(["5"], stale.Values("Retry-After"));
        Assert.Equal(["no-store"], stale.Values("Cache-Control"));
        // The cause is kept for the log, so the client gets the id of the request that the warning names.
        Assert.Matches($"^{Regex.Escape(Changed)} Request id: [^ ]+$", ServiceException(stale.Text));
        Assert.True(host.State.Works("city"));

        // The loop rests the pace of 5 s from the end of its last round, at 0 s, and then inspects parcels.
        await LoopRig.UntilAsync(() => host.Clock.Waits.Contains(SnapshotLoader.RetryEvery), "the loop is woken");
        host.Clock.Advance(SnapshotLoader.RetryEvery);
        await LoopRig.UntilAsync(() => host.State.Current!.Unavailable.Any(), "parcels is switched off");
        await LoopRig.UntilAsync(() => host.Clock.Waits.Contains(TimeSpan.FromSeconds(60)), "the pace of misfits");

        Assert.Equal(
            [
                (
                    LogLevel.Information,
                    "Layer parcels no longer fits what was known of its table. It is inspected again."
                ),
                (LogLevel.Warning, $"Configuration: {Refused}"),
            ],
            host.Log.Lines[mark..]
                .Where(l => l.Category == typeof(SnapshotLoader).FullName)
                .Select(l => (l.Level, l.Text))
        );
        var stalePart = WmsWarnings(host, mark, host.Log.Lines.Length);
        Assert.Contains(Chain(Assert.Single(stalePart)), m =>
            m.StartsWith("A condition is not valid: ", StringComparison.Ordinal)
        );

        // Three maps at 23, 41 and 59 s, all within the pace of 60 s.
        var off = host.Log.Lines.Length;
        for (var map = 0; map < 3; map++)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(18));
            AssertOff(await host.GetAsync(Inside));
            var health = await host.GetAsync("/health/ready");
            Assert.Equal((200, """{"status":"degraded","unavailable_layers":1}"""), (health.Status, health.Text));
            Assert.True(host.State.Works("city"));
        }

        // At 65 s the pace of misfits is over: the next inspection, and the only one since the layer went off.
        host.Clock.Advance(TimeSpan.FromSeconds(6));
        await LoopRig.UntilAsync(() => host.InspectedAt("parcels").Length == 3, "parcels is inspected at 65 s");
        Assert.Equal([0.0, 5.0, 65.0], host.InspectedAt("parcels"));
        AssertOff(await host.GetAsync(Inside));
        Assert.Empty(WmsWarnings(host, off, host.Log.Lines.Length)); // a layer that is off has no cause to log
    }

    /// <summary>The causes of the warnings that the WMS wrote between two marks of the log.</summary>
    private static Exception?[] WmsWarnings(Server host, int from, int to) =>
        [
            .. host
                .Log.Lines[from..to]
                .Where(l => l.Level == LogLevel.Warning && l.Category == "Mapvolt.Protocols.Wms.WmsHandler")
                .Select(l => l.Error),
        ];

    private static IEnumerable<string> Chain(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
        {
            yield return error.Message;
        }
    }

    [Fact]
    public async Task Style_conditions_the_source_can_build_on_an_enum_draw_the_map()
    {
        await CreateAsync($"{Schema}.kind");
        await using var host = await Server.StartAsync(
            Document("""{ when: { kind: a }, fill: "#1040c0" }, { when: { kind: [a, b] }, fill: "#c04010" }""")
        );

        AssertDrawn(await host.GetAsync(Inside));
        var health = await host.GetAsync("/health/ready");
        Assert.Equal((200, """{"status":"ready"}"""), (health.Status, health.Text));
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

    /// <summary>The real PostGIS source, the WMS, the WFS and the health, with the loop on a clock that the test moves.</summary>
    internal sealed class Server(string text) : IVectorSources, IAsyncDisposable
    {
        private readonly ConfigurationDocument _document = ConfigurationDocument.Parse(text).Document!;
        private readonly ClosedFormProjection _projection = new();
        private readonly ConcurrentQueue<(string Layer, double At)> _inspected = new();
        private readonly ConcurrentQueue<string> _inspectionsEnded = new();
        private readonly StringWriter _errors = new();
        private readonly Outcome _outcome = new();
        private PostGisSources? _postgres;
        private SnapshotLoader? _loader;
        private WebApplication? _app;
        private HttpClient? _client;

        public ManualClock Clock { get; } = new();
        public ServerState State { get; } = new();
        public CapturedLog Log { get; } = new();
        public string[] ErrorLines => _errors.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        public int ExitCode => _outcome.ExitCode;
        public bool Stopping => _app!.Lifetime.ApplicationStopping.IsCancellationRequested;

        /// <summary>The seconds on the clock at which the loop inspected this layer.</summary>
        public double[] InspectedAt(string layer) => [.. _inspected.Where(i => i.Layer == layer).Select(i => i.At)];

        /// <summary>The inspections of this layer that have ended, with facts or with an error.</summary>
        public int InspectionsEnded(string layer) => _inspectionsEnded.Count(name => name == layer);

        public static async Task<Server> StartAsync(string text, bool ready = true)
        {
            TestDatabase.ConnectionString(); // skips without a database
            var host = new Server(text);
            var document = host._document;
            host._postgres = new PostGisSources(
                document.Sources,
                ConnectionReference.Resolve,
                host._projection,
                PostGisLimits.From(document.Server.Limits),
                time: host.Clock
            );
            var observed = new ObservedSources(host, host.State, TimeSpan.FromSeconds(1.5), host.Clock);
            var budget = new MemoryBudget();
            var slots = new CpuSlots();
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
                new MapRenderer(observed, host._projection, new SkiaRasterizer(), new PngEncoder(), budget, slots)
            );
            builder.Services.AddSingleton(new FeatureReader(observed, host._projection, budget, slots));
            var app = builder.Build();
            Health.Map(app, host.State);
            app.MapWms(new WmsOptions { PictureSide = s => budget.PictureSideFor(s.Server.Limits) });
            app.MapWfs(new WfsOptions { PublicAddress = PublicAddress.Of });
            host._app = app;
            host._loader = new SnapshotLoader(
                document,
                "m.yaml",
                observed,
                host._projection,
                host.State,
                host._outcome,
                Secrets.None,
                app.Lifetime,
                app.Services.GetRequiredService<ILoggerFactory>().CreateLogger<SnapshotLoader>(),
                host._errors,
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
            if (ready)
            {
                await LoopRig.UntilAsync(() => host.State.IsReady, "the first round");
            }
            return host;
        }

        /// <summary>
        /// An inspection on the inner source, past the host, whose facts are dropped. It teaches the source the table.
        /// Without the conditions of the styles, which it would refuse before it learns anything.
        /// </summary>
        public async Task InspectInnerAsync(string layer) =>
            await _postgres!
                .Get("city")
                .InspectAsync(_document.Layers.Single(l => l.Name == layer) with { StyleConditions = [] }, Ct);

        /// <summary>The PostGIS source, which notes when the host inspects a layer.</summary>
        public IVectorSource Get(string name) => new Noted(this, _postgres!.Get(name));

        private sealed class Noted(Server host, IVectorSource inner) : IVectorSource
        {
            public async ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct)
            {
                host._inspected.Enqueue((layer.Name, TimeSpan.FromTicks(host.Clock.GetTimestamp()).TotalSeconds));
                try
                {
                    return await inner.InspectAsync(layer, ct);
                }
                finally
                {
                    host._inspectionsEnded.Enqueue(layer.Name);
                }
            }

            public IAsyncEnumerable<RawChunk> ReadAsync(
                IReadOnlyList<LayerQuery> queries,
                IMemoryLease memory,
                CancellationToken ct
            ) => inner.ReadAsync(queries, memory, ct);

            public DecodeResult Decode(RawChunk chunk, IMemoryLease memory) => inner.Decode(chunk, memory);

            public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) =>
                inner.PollAsync(layer, ct);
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
