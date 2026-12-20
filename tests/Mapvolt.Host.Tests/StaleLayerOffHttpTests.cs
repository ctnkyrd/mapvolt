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
/// A table made again that no longer fits a layer at all, end to end. Two layers read one table; only parcels publishes
/// the column note. The table is made again in EPSG:3857 without that column, and an inspection of the other layer
/// teaches the source the new table. Maps of parcels are then 503 because the table changed, and the server stays
/// ready. The loop inspects parcels again, finds the column missing, and switches the layer off with one warning: its
/// maps and pages stay 503, now with the reason of a layer that is off, and the health counts it as unavailable.
/// </summary>
public sealed class StaleLayerOffHttpTests : IClassFixture<StaleLayerOffHttpTests.Database>
{
    private const string Schema = "stale_layer_off_tests";

    private const string Changed =
        "Source city, layer parcels: the table has changed since the configuration was loaded. "
        + "Ask the operator to check it.";

    /// <summary>What a client reads of a layer that is off because its table does not fit: no name of a column.</summary>
    private const string OffReason = "It does not fit its table any more; the operator has to check it.";

    private const string Document = $$"""
        version: 1
        limits: { deadline: 3s }
        sources:
          city: { type: postgis, connection: "env:{{TestDatabase.Variable}}" }
        layers:
          parcels: { source: city, table: {{Schema}}.parcels, properties: [note], styles: { default: { rules: [ { fill: "#1040c0" } ] } } }
          outline: { source: city, table: {{Schema}}.parcels }
        """;

    private const string Map =
        "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=parcels&STYLES=&CRS=EPSG:3857"
        + "&BBOX=3640000,4844000,3651000,4858000&WIDTH=64&HEIGHT=64&FORMAT=image/png";

    private const string Page = "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=parcels";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task CreateAsync(int srid, bool withNote) =>
        Database.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Schema}.parcels;
            CREATE TABLE {Schema}.parcels (id int PRIMARY KEY, {(
                withNote ? "note text, " : ""
            )}geom geometry(Polygon, {srid}));
            INSERT INTO {Schema}.parcels (id, geom)
              SELECT id, ST_Transform(ST_GeomFromText(wkt, 4326), {srid})
              FROM (VALUES (1, 'POLYGON((32 39.5, 32.75 39.5, 32.75 40.5, 32 40.5, 32 39.5))')) AS p(id, wkt);
            """
        );

    private static string ServiceException(string xml) =>
        XDocument.Parse(xml).Root!.Elements().Single(e => e.Name.LocalName == "ServiceException").Value.Trim();

    private static string ExceptionText(string xml) =>
        XDocument.Parse(xml).Root!.Descendants().Single(e => e.Name.LocalName == "ExceptionText").Value;

    [Fact]
    public async Task A_stale_layer_whose_table_no_longer_fits_is_switched_off_and_keeps_answering_503()
    {
        await CreateAsync(4326, withNote: true);
        await using var host = await Server.StartAsync();
        Assert.Equal(200, (await host.GetAsync(Map)).Status);

        await CreateAsync(3857, withNote: false);
        await host.InspectAsync("outline");
        var stale = await host.GetAsync(Map);
        Assert.True(stale.Status == 503, $"GetMap after the table changed: {stale.Status} {stale.Text}");
        Assert.Equal(Changed, ServiceException(stale.Text));
        Assert.Equal((200, """{"status":"ready"}"""), await host.HealthAsync());
        var lines = host.Log.Lines.Length;

        for (var second = 1; second <= 10; second++)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            await SilentRig.SettleAsync();
        }
        await LoopRig.UntilAsync(
            () => host.State.Current!.Unavailable.Any(u => u.Definition.Name == "parcels"),
            "parcels switched off"
        );

        var map = await host.GetAsync(Map);
        var page = await host.GetAsync(Page);
        Assert.True(map.Status == 503, $"GetMap of parcels when it is off: {map.Status} {map.Text}");
        Assert.True(page.Status == 503, $"GetFeature of parcels when it is off: {page.Status} {page.Text}");
        Assert.Equal(
            $"Layer parcels cannot be drawn now, so no map was drawn. {OffReason} Try again later, or ask without this layer.",
            ServiceException(map.Text)
        );
        Assert.Equal($"Layer parcels cannot be read now. {OffReason} Try again later.", ExceptionText(page.Text));
        Assert.Equal((200, """{"status":"degraded","unavailable_layers":1}"""), await host.HealthAsync());

        var said = host.Log.Lines[lines..].Select(l => $"{l.Level}: {l.Text}").ToArray();
        Assert.Single(said, l => l.StartsWith("Information: Layer parcels no longer fits", StringComparison.Ordinal));
        Assert.Single(said, l => l.StartsWith("Warning: ", StringComparison.Ordinal) && l.Contains("note"));
    }

    internal sealed record Answer(int Status, byte[] Bytes)
    {
        public string Text => System.Text.Encoding.UTF8.GetString(Bytes);
    }

    /// <summary>The schema of these tests, made before the first and dropped after the last.</summary>
    public sealed class Database : IAsyncLifetime
    {
        private const long RunLock = 7_203_114_013;

        private NpgsqlConnection? _run;

        public async ValueTask InitializeAsync()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
            {
                return; // every test skips
            }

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

    /// <summary>The real PostGIS source, WMS, WFS and health, wired as the host wires them, with the loop on a test clock.</summary>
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
            await LoopRig.UntilAsync(() => host.State.IsReady, "the first round");
            return host;
        }

        /// <summary>An inspection on the inner source, past the host, whose facts are dropped.</summary>
        public async Task InspectAsync(string layer) =>
            await _postgres!.Get("city").InspectAsync(_document.Layers.Single(l => l.Name == layer), Ct);

        public async Task<Answer> GetAsync(string target)
        {
            using var response = await _client!.GetAsync(target, Ct);
            return new((int)response.StatusCode, await response.Content.ReadAsByteArrayAsync(Ct));
        }

        public async Task<(int, string)> HealthAsync()
        {
            var answer = await GetAsync("/health/ready");
            return (answer.Status, answer.Text);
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
