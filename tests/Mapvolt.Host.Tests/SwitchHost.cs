using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Engine;
using Mapvolt.Render;
using Mapvolt.Sources.PostGis;
using Mapvolt.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The schemas <c>switch_tests_a</c> with the ids 1 to 3 and <c>switch_tests_b</c> with 101 to 105. An advisory lock keeps
/// a second run from dropping them meanwhile.
/// </summary>
public sealed class SwitchDatabase : IAsyncLifetime
{
    private const long RunLock = 7_203_114_031;
    private NpgsqlConnection? _run;

    public async ValueTask InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            return; // every test skips
        }
        _run = await OpenAsync();
        await RunAsync(_run, $"SET lock_timeout = '10min'; SELECT pg_advisory_lock({RunLock})");
        foreach (var (schema, first, last) in new[] { ("switch_tests_a", 1, 3), ("switch_tests_b", 101, 105) })
        {
            await RunAsync(
                _run,
                $"""
                DROP SCHEMA IF EXISTS {schema} CASCADE;
                CREATE SCHEMA {schema};
                CREATE TABLE {schema}.places (id integer PRIMARY KEY, geom geometry(Polygon, 3857));
                INSERT INTO {schema}.places SELECT i, ST_MakeEnvelope(0, 0, 1000, 1000, 3857)
                  FROM generate_series({first}, {last}) i;
                ANALYZE {schema}.places;
                CREATE VIEW {schema}.slow AS SELECT * FROM {schema}.places WHERE id % 100 <> 1 OR pg_sleep(0.3) IS NOT NULL;
                """
            );
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_run is not null)
        {
            await RunAsync(_run, "DROP SCHEMA switch_tests_a CASCADE; DROP SCHEMA switch_tests_b CASCADE");
            await _run.DisposeAsync(); // no pool: this ends the session and its lock
        }
    }

    public static async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(TestDatabase.ConnectionString() + ";Pooling=false");
        await connection.OpenAsync();
        return connection;
    }

    /// <summary>Holds the table of schema <c>a</c>, so that every query on it waits until the connection is closed.</summary>
    public static async Task<NpgsqlConnection> LockAsync()
    {
        var holder = await OpenAsync();
        await RunAsync(holder, "BEGIN; LOCK TABLE switch_tests_a.places IN ACCESS EXCLUSIVE MODE");
        return holder;
    }

    /// <summary>Until this many queries wait for the table that <see cref="LockAsync"/> holds.</summary>
    public static async Task UntilWaitingAsync(int queries)
    {
        const string Waiting =
            "SELECT count(*) FROM pg_locks WHERE NOT granted AND relation = 'switch_tests_a.places'::regclass";
        await using var watch = await OpenAsync();
        await SwitchHost.UntilAsync(async () => (long)(await RunAsync(watch, Waiting))! == queries, "the queries wait");
    }

    public static async Task<object?> RunAsync(NpgsqlConnection on, string sql)
    {
        await using var command = new NpgsqlCommand(sql, on) { CommandTimeout = 0 };
        return await command.ExecuteScalarAsync();
    }
}

/// <summary>What a client got. The revision is that of the header.</summary>
internal sealed record Got(int Status, string? Revision, byte[] Body)
{
    public string Text => Encoding.UTF8.GetString(Body);

    /// <summary>The answer asks for a key.</summary>
    public bool Asks { get; init; }
}

/// <summary>The host in this process. Its first configuration is its own, the test builds the next ones.</summary>
internal sealed class SwitchHost : IAsyncDisposable
{
    private const string Page = "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:";
    public const string Map =
        "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=places&STYLES=&CRS=EPSG:3857&BBOX=100,100,900,900&WIDTH=64&HEIGHT=64&FORMAT=image/png";
    public const string Json = Page + "places&COUNT=10&OUTPUTFORMAT=application/geo%2Bjson";
    public const string Hits = Page + "places&RESULTTYPE=hits";
    public const string Slow = Page + "slow&COUNT=10";
    public const string Capabilities = "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetCapabilities";

    private readonly WebApplication _app;
    private readonly string _folder;
    private readonly HttpClient _client;

    private SwitchHost(WebApplication app, string folder)
    {
        (_app, _folder) = (app, folder);
        _client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(60) };
        All = app.Services.GetRequiredService<LiveConfigurations>();
    }

    private readonly ConcurrentDictionary<string, char> _schemas = new();

    /// <summary>The revision that the server gave its first configuration.</summary>
    public string First { get; private set; } = "";

    /// <summary>The schema that belongs to the revision of an answer.</summary>
    public char SchemaOf(Got got) => _schemas[got.Revision!];

    private static char SchemaOf(string text) => text.Contains("Schema a", StringComparison.Ordinal) ? 'a' : 'b';

    public LiveConfigurations All { get; }
    public TimeSpan ShutdownTime => _app.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout;
    public int ExitCode => _app.Services.GetRequiredService<Outcome>().ExitCode;

    /// <summary>The document of schema <c>a</c> or <c>b</c>: the same layers, another title, colour, table and source.</summary>
    /// <param name="connection">The file that holds the connection.</param>
    /// <param name="slow">With the view that takes 0.3 s.</param>
    public static string Document(char schema, string connection, int deadline = 10, bool slow = false) => $$"""
        version: 1
        server: { title: "Schema {{schema}}" }
        limits: { deadline: {{deadline}}s }
        sources: { city_{{schema}}: { type: postgis, connection: "file:{{connection}}" } }
        layers:
          places:
            source: city_{{schema}}
            table: switch_tests_{{schema}}.places
            styles: { default: { rules: [ { fill: "{{(schema == 'a' ? "#c01010" : "#1040c0")}}" } ] } }
          {{(slow ? $"slow: {{ source: city_{schema}, table: switch_tests_{schema}.slow, key: [id] }}" : "")}}
        """;

    public static async Task<SwitchHost> StartAsync(Func<string, string> document, string? connection = null)
    {
        var folder = Directory.CreateTempSubdirectory("mapvolt-switch-").FullName;
        var reference = Path.Combine(folder, "connection");
        await File.WriteAllTextAsync(reference, connection ?? TestDatabase.ConnectionString());
        var file = Path.Combine(folder, "mapvolt.yaml");
        await File.WriteAllTextAsync(file, document(reference));
        var app = MapvoltHost.Build(["serve", "--listen", "127.0.0.1:0", "--config", file]);
        await app.StartAsync();
        var host = new SwitchHost(app, folder) { Reference = reference };
        await UntilAsync(async () => (await host.GetAsync("/health/ready")).Status == 200, "the server is ready");
        var first = await host.GetAsync(Capabilities);
        host.First = first.Revision!;
        host._schemas[host.First] = SchemaOf(first.Text);
        return host;
    }

    /// <summary>A file with the connection of the first configuration.</summary>
    public string Reference { get; private init; } = "";

    /// <summary>Waits until no replaced configuration is open, then builds the next one and switches to it.</summary>
    /// <param name="connections">The most connections of the next one. Null: as the host has it.</param>
    public async Task SwitchAsync(long revision, string text, int? connections = null)
    {
        var ct = TestContext.Current.CancellationToken;
        await All.UntilSettledAsync(ct);
        var parsed = ConfigurationDocument.Parse(text);
        Assert.True(parsed.IsValid, "The document is refused:\n" + string.Join("\n", parsed.Errors));
        var services = _app.Services;
        var limits = PostGisLimits.From(parsed.Document!.Server.Limits);
        var projection = services.GetRequiredService<IProjection>();
        var postgres = new PostGisSources(
            parsed.Document.Sources,
            ConnectionReference.Resolve,
            projection,
            limits with
            {
                MaxConnections = connections ?? limits.MaxConnections,
            }
        );
        var state = new ServerState();
        var sources = new ObservedSources(postgres, state);
        var result = await SnapshotCompiler.CompileAsync(parsed.Document, revision, sources, projection, ct);
        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        state.Activate(result.Snapshot);
        var loop = new SnapshotLoader(
            parsed.Document,
            "next.yaml",
            sources,
            projection,
            state,
            new Outcome(),
            services.GetRequiredService<Secrets>(),
            services.GetRequiredService<IHostApplicationLifetime>(),
            services.GetRequiredService<ILogger<SnapshotLoader>>(),
            TextWriter.Null,
            SnapshotLoader.RetryEvery
        );
        loop.Adopt(ImmutableArray<string>.Empty);
        var (budget, slots) = (services.GetRequiredService<MemoryBudget>(), services.GetRequiredService<CpuSlots>());
        var maps = new MapRenderer(sources, projection, new SkiaRasterizer(), new PngEncoder(), budget, slots);
        var features = new FeatureReader(sources, projection, budget, slots);
        _schemas[$"{revision}"] = SchemaOf(text); // before an answer can show it
        All.Switch(new LiveConfiguration(parsed.Document, state, maps, features, loop, postgres));
    }

    public async Task<Got> GetAsync(string path)
    {
        using var answer = await _client.GetAsync(path, TestContext.Current.CancellationToken);
        var revision = answer.Headers.TryGetValues("Mapvolt-Revision", out var found) ? found.Single() : null;
        var body = await answer.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        return new Got((int)answer.StatusCode, revision, body) { Asks = answer.Headers.WwwAuthenticate.Count > 0 };
    }

    public Task StopAsync() => _app.StopAsync(TestContext.Current.CancellationToken);

    public static async Task UntilAsync(Func<Task<bool>> done, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!await done())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"Not after 20 s: {what}.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await _app.StopAsync(limit.Token);
        await _app.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }
}
