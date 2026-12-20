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
/// A table made again with another SRID, end to end: the real PostGIS source, the WMS, the WFS and the health, wired
/// as the host wires them, with the loop on a clock that the test moves. Until the layer is inspected again its maps
/// and pages are 503 with the text of a table that has changed, never a complete map in the wrong place. Within 10 s
/// the layer is drawn with its new facts, and the server stays ready throughout.
/// </summary>
public sealed class StaleLayerHttpTests : IClassFixture<StaleLayerHttpTests.Database>
{
    private const string Schema = "stale_layer_tests";

    private const string Changed =
        "Source city, layer parcels: the table has changed since the configuration was loaded. "
        + "Ask the operator to check it.";

    private const string Document = $$"""
        version: 1
        limits: { deadline: 3s }
        sources:
          city: { type: postgis, connection: "env:{{TestDatabase.Variable}}" }
        layers:
          parcels: { source: city, table: {{Schema}}.parcels, styles: { default: { rules: [ { fill: "#1040c0" } ] } } }
        """;

    private static readonly string Inside = GetMap("3640000,4844000,3651000,4858000");
    private static readonly string Nothing = GetMap("0,0,11000,14000");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string GetMap(string box) =>
        $"/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=parcels&STYLES=&CRS=EPSG:3857&BBOX={box}"
        + "&WIDTH=64&HEIGHT=64&FORMAT=image/png";

    private static string GetFeature(string more = "") =>
        $"/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=parcels{more}";

    /// <summary>Two polygons around Ankara, in the SRID given; in 3857 they are the same polygons, transformed.</summary>
    private static Task CreateAsync(int srid) =>
        Database.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Schema}.parcels;
            CREATE TABLE {Schema}.parcels (id int PRIMARY KEY, geom geometry(Polygon, {srid}));
            INSERT INTO {Schema}.parcels
              SELECT id, ST_Transform(ST_GeomFromText(wkt, 4326), {srid})
              FROM (VALUES (1, 'POLYGON((32 39.5, 32.75 39.5, 32.75 40.5, 32 40.5, 32 39.5))'),
                           (2, 'POLYGON((32.75 39.5, 33.5 39.5, 33.5 40.5, 32.75 40.5, 32.75 39.5))')) AS p(id, wkt);
            """
        );

    [Fact]
    public async Task A_table_made_again_with_another_SRID_is_503_until_it_is_drawn_with_its_new_facts_within_10_s()
    {
        await CreateAsync(4326);
        await using var host = await Server.StartAsync();
        var blank = await host.GetAsync(Nothing);
        var drawn = await host.GetAsync(Inside);
        Assert.Equal((200, 200), (blank.Status, drawn.Status));
        Assert.NotEqual(blank.Bytes, drawn.Bytes);

        await CreateAsync(3857);
        await host.InspectAgainAsync();
        var map = await host.GetAsync(Inside);
        var page = await host.GetAsync(GetFeature());
        var hits = await host.GetAsync(GetFeature("&RESULTTYPE=hits"));

        var same = map.Bytes.SequenceEqual(blank.Bytes) ? ", the same picture as one of an empty box" : "";
        Assert.True(map.Status == 503, $"GetMap after the table changed: {map}{same}");
        Assert.Equal(["5"], map.Values("Retry-After"));
        Assert.Equal(["no-store"], map.Values("Cache-Control"));
        var report = XDocument.Parse(map.Text).Root!;
        Assert.Equal("ServiceExceptionReport", report.Name.LocalName);
        var exception = report.Elements().Single(e => e.Name.LocalName == "ServiceException");
        Assert.Equal(Changed, exception.Value.Trim());
        Assert.Null(exception.Attribute("code"));
        foreach (var answer in new[] { page, hits })
        {
            Assert.True(answer.Status == 503, $"GetFeature after the table changed: {answer}");
            Assert.Equal(["5"], answer.Values("Retry-After"));
            var owsException = XDocument
                .Parse(answer.Text)
                .Root!.Elements()
                .Single(e => e.Name.LocalName == "Exception");
            Assert.Equal("NoApplicableCode", owsException.Attribute("exceptionCode")?.Value);
            Assert.Equal(Changed, owsException.Elements().Single(e => e.Name.LocalName == "ExceptionText").Value);
        }
        await host.AssertReadyAsync();

        var before = host.State.Current;
        for (var second = 1; second <= 10; second++)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            await SilentRig.SettleAsync();
            await host.AssertReadyAsync();
        }
        await LoopRig.UntilAsync(() => !ReferenceEquals(before, host.State.Current), "parcels with its new facts");
        var again = await host.GetAsync(Inside);

        Assert.True(again.Status == 200, $"GetMap 10 s after the table changed: {again}");
        Assert.NotEqual(blank.Bytes, again.Bytes);
        Assert.Equal("EPSG:3857", host.State.Current!.Layers["parcels"].Facts.Crs.Id);
        await host.AssertReadyAsync();
    }

    /// <summary>The refusal has no inner exception: no line for each tile or page.</summary>
    [Fact]
    public async Task Maps_and_pages_of_a_layer_whose_table_changed_write_no_line()
    {
        await CreateAsync(4326);
        await using var host = await Server.StartAsync();
        await CreateAsync(3857);
        await host.InspectAgainAsync();
        var lines = host.Log.Lines.Length;

        for (var i = 0; i < 200; i++)
        {
            Assert.Equal(503, (await host.GetAsync(Inside)).Status);
        }
        for (var i = 0; i < 50; i++)
        {
            Assert.Equal(503, (await host.GetAsync(GetFeature())).Status);
        }

        Assert.Empty(host.Log.Lines[lines..].Select(l => $"{l.Level} {l.Category}: {l.Text}"));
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
        private const long RunLock = 7_203_114_012;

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

        /// <summary>
        /// What an inspection of another layer on the same table would do, and the loop does for a layer that does not
        /// fit, every 60 s: the source learns the table as it is now. The facts of parcels stay as they were.
        /// </summary>
        public async Task InspectAgainAsync() =>
            await _postgres!.Get("city").InspectAsync(_document.Layers.Single(), Ct);

        public async Task<Answer> GetAsync(string target)
        {
            using var response = await _client!.GetAsync(target, Ct);
            var headers = response
                .Headers.Concat(response.Content.Headers)
                .SelectMany(h => h.Value.Select(v => (h.Key, Value: v)))
                .ToLookup(h => h.Key, h => h.Value, StringComparer.OrdinalIgnoreCase);
            return new((int)response.StatusCode, headers, await response.Content.ReadAsByteArrayAsync(Ct));
        }

        public async Task AssertReadyAsync()
        {
            var answer = await GetAsync("/health/ready");
            Assert.Equal((200, """{"status":"ready"}"""), (answer.Status, answer.Text));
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
