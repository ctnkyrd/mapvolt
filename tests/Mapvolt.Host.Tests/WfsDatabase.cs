using System.Collections.Concurrent;
using System.Xml.Linq;
using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Engine;
using Mapvolt.Projection;
using Mapvolt.Protocols.Wfs;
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
/// The schema <c>wfs_db_tests</c> in the test database: created before the first test of a class, dropped after the
/// last one. An advisory lock keeps a second run from dropping it meanwhile.
/// </summary>
public sealed class WfsDatabase : IAsyncLifetime
{
    public const string Schema = "wfs_db_tests";
    private const long RunLock = 7203114010;

    // Grid of 200 x 125 points, 1 km apart, ids 1 to 25,000. A third each of kind a, b and h.
    private const string Seed = $"""
        SET statement_timeout = '60s';
        DROP SCHEMA IF EXISTS {Schema} CASCADE;
        CREATE SCHEMA {Schema};
        CREATE TABLE {Schema}.many (id integer PRIMARY KEY, kind text NOT NULL, geom geometry(Point, 3857));
        INSERT INTO {Schema}.many SELECT i, (ARRAY['a', 'b', 'h'])[i % 3 + 1],
            ST_SetSRID(ST_MakePoint((i % 200) * 1000 + 500, (i / 200) * 1000 + 500), 3857)
            FROM generate_series(1, 25000) i;
        CREATE INDEX ON {Schema}.many USING gist (geom);
        ANALYZE {Schema}.many;

        CREATE TABLE {Schema}.places (id integer PRIMARY KEY, geom geometry(Point, 4326));
        INSERT INTO {Schema}.places SELECT 100 * x + y, ST_SetSRID(ST_MakePoint(26 + x, 36 + y * 0.5), 4326)
            FROM generate_series(0, 18) x, generate_series(0, 12) y;

        CREATE TABLE {Schema}.guarded (id integer PRIMARY KEY, kind text, geom geometry(Geometry, 3857));
        INSERT INTO {Schema}.guarded SELECT i, (ARRAY['a', 'b'])[i % 2 + 1],
            ST_SetSRID(ST_MakePoint(i * 1000 + 500, 500), 3857) FROM generate_series(1, 20) i;
        INSERT INTO {Schema}.guarded VALUES
            (21, 'a', NULL),
            (22, 'b', 'SRID=3857;POLYGON EMPTY'),
            (101, 'h', ST_SetSRID(ST_MakePolygon(ST_MakeLine(ARRAY[ST_MakePoint(0, 0), ST_MakePoint(10, 0),
                ST_MakePoint(10, 'NaN'), ST_MakePoint(0, 10), ST_MakePoint(0, 0)])), 3857)),
            (102, 'h', ST_SetSRID(ST_MakeLine(ST_MakePoint('Infinity', 5), ST_MakePoint(0, 0)), 3857)),
            (103, 'h', 'SRID=3857;POINT(2000000000 5)'),
            (104, 'h', 'SRID=3857;POINT(1500 500)'),
            (105, NULL, 'SRID=3857;POINT(2500 500)'),
            (106, 'c', ST_SetSRID(ST_MakeLine(ST_MakePoint(1, 1), ST_MakePoint(1, 'NaN')), 3857));

        CREATE TYPE {Schema}.level AS ENUM ('low', 'mid', 'high');
        CREATE DOMAIN {Schema}.amount AS integer CHECK (VALUE >= 0);
        CREATE DOMAIN {Schema}.day AS date;
        CREATE TABLE {Schema}.odd (id integer PRIMARY KEY, u uuid, state {Schema}.level, tags integer[],
            n {Schema}.amount, d {Schema}.day, geom geometry(Point, 3857));
        INSERT INTO {Schema}.odd VALUES
            (1, '00000000-0000-0000-0000-000000000001', 'low', ARRAY[1, 2], 1, '2026-01-01', 'SRID=3857;POINT(1 1)'),
            (2, '00000000-0000-0000-0000-000000000002', 'high', ARRAY[3], 2, '2026-01-02', 'SRID=3857;POINT(2000000000 5)');

        CREATE TABLE {Schema}.changing (id integer PRIMARY KEY, kind text, geom geometry(Point, 3857));
        INSERT INTO {Schema}.changing VALUES (1, 'a', 'SRID=3857;POINT(1 1)'), (2, 'h', 'SRID=3857;POINT(2 2)');
        CREATE TABLE {Schema}.retyped (id integer PRIMARY KEY, kind text, geom geometry(Point, 3857));
        INSERT INTO {Schema}.retyped VALUES (1, 'a', 'SRID=3857;POINT(1 1)'), (2, 'h', 'SRID=3857;POINT(2 2)');

        CREATE TABLE {Schema}.polar (id integer PRIMARY KEY, geom geometry(Point, 4326));
        INSERT INTO {Schema}.polar VALUES (1, 'SRID=4326;POINT(30 40)'), (2, 'SRID=4326;POINT(30 95)');

        CREATE TABLE {Schema}.big (id integer PRIMARY KEY, geom geometry(Polygon, 3857));
        INSERT INTO {Schema}.big SELECT i, ST_Buffer(ST_SetSRID(ST_MakePoint(i * 10000, 0), 3857), 1000, 50000)
            FROM generate_series(1, 2) i;

        CREATE TABLE {Schema}.gone (id integer PRIMARY KEY, geom geometry(Point, 3857));
        INSERT INTO {Schema}.gone VALUES (1, 'SRID=3857;POINT(1 1)');

        CREATE TABLE {Schema}.pause (seconds float8 NOT NULL);
        INSERT INTO {Schema}.pause VALUES (0);
        CREATE VIEW {Schema}.slow AS SELECT m.id, m.geom FROM {Schema}.many m
            WHERE (SELECT pg_sleep(seconds) FROM {Schema}.pause) IS NOT NULL;
        """;

    private NpgsqlConnection? _run;

    public async ValueTask InitializeAsync()
    {
        var text = Environment.GetEnvironmentVariable(TestDatabase.Variable);
        if (string.IsNullOrEmpty(text))
        {
            return; // every test skips
        }

        // No pool: closing ends the session and with it the lock.
        _run = new NpgsqlConnection(text + ";Pooling=false");
        await _run.OpenAsync();
        await using (
            var wait = new NpgsqlCommand($"SET lock_timeout = '10min'; SELECT pg_advisory_lock({RunLock})", _run)
        )
        {
            wait.CommandTimeout = 0;
            await wait.ExecuteNonQueryAsync();
        }

        await RunAsync(Seed);
    }

    public async ValueTask DisposeAsync()
    {
        if (_run is null)
        {
            return;
        }

        await RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        await _run.DisposeAsync();
    }

    public static async Task RunAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(TestDatabase.ConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The ids that PostgreSQL itself finds, sorted.</summary>
    public static async Task<List<long>> IdsAsync(string where, string table = "many")
    {
        await using var connection = new NpgsqlConnection(TestDatabase.ConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT id::bigint FROM {Schema}.{table} WHERE {where} ORDER BY id",
            connection
        );
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<long>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }
        return ids;
    }
}

/// <summary>The real source, Engine and WFS handler in a Kestrel on a free port, without the host.</summary>
internal sealed class WfsOverDatabase : IAsyncDisposable
{
    public const string Address = "http://wfs.test";

    private readonly WebApplication _app;
    private readonly PostGisSources _sources;
    private readonly CpuSlots _slots = new(4);

    private WfsOverDatabase(Snapshot snapshot, PostGisSources sources, IProjection projection, MemoryBudget budget)
    {
        _sources = sources;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.WebHost.UseSetting(WebHostDefaults.HttpPortsKey, "");
        builder.Logging.ClearProviders().AddProvider(Log).SetMinimumLevel(LogLevel.Information);
        builder.Services.AddSingleton<ISnapshotProvider>(new Fixed(snapshot));
        builder.Services.AddSingleton(new FeatureReader(sources, projection, budget, _slots));
        builder.Services.AddSingleton(projection);
        _app = builder.Build();
        _app.Use(
            async (context, next) =>
            {
                RequestIds.Enqueue(context.TraceIdentifier);
                await next(context);
            }
        );
        _app.MapWfs(new WfsOptions { PublicAddress = (_, _) => Address });
        _app.Start();
        Client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public HttpClient Client { get; }
    public Lines Log { get; } = new();
    public ConcurrentQueue<string> RequestIds { get; } = new();

    public static async Task<WfsOverDatabase> StartAsync(string layers, string limits = "", long memory = 1L << 32)
    {
        TestDatabase.ConnectionString();
        var text = $"""
            version: 1
            {limits}
            sources:
              db: {"{"} type: postgis, connection: "env:{TestDatabase.Variable}" {"}"}
            layers:
            {layers}
            """;
        var parsed = ConfigurationDocument.Parse(text);
        var document = parsed.Document ?? throw new InvalidOperationException(text);
        var projection = new ClosedFormProjection();
        var sources = new PostGisSources(
            document.Sources,
            ConnectionReference.Resolve,
            projection,
            PostGisLimits.From(document.Server.Limits)
        );
        var result = await SnapshotCompiler.CompileActiveAsync(
            document,
            1,
            sources,
            projection,
            TestContext.Current.CancellationToken
        );
        Assert.Empty(result.Misfits);
        Assert.Empty(result.Snapshot.Unavailable);
        return new WfsOverDatabase(result.Snapshot, sources, projection, new MemoryBudget(memory));
    }

    /// <summary>One layer of a table in the schema of the tests.</summary>
    public static string Layer(string name, string table, string more = "") =>
        $"  {name}:\n    source: db\n    table: {WfsDatabase.Schema}.{table}\n{more}";

    public async Task<(int Status, string Body, HttpResponseMessage Response)> GetAsync(string query)
    {
        var response = await Client.GetAsync($"/wfs?{query}", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return ((int)response.StatusCode, body, response);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
        await _sources.DisposeAsync();
        _slots.Dispose();
    }

    private sealed class Fixed(Snapshot snapshot) : ISnapshotProvider
    {
        public Snapshot? Current => snapshot;
    }

    public sealed record Line(string Category, LogLevel Level, string Text)
    {
        /// <summary>The named values of the message, such as {Layer}.</summary>
        public IReadOnlyList<KeyValuePair<string, object?>> Fields { get; init; } = [];

        /// <summary>The value of a name, whatever its case, as text. Null: the message has no such name.</summary>
        public string? Field(string name) =>
            Fields
                .Where(field => string.Equals(field.Key, name, StringComparison.OrdinalIgnoreCase))
                .Select(field => Convert.ToString(field.Value, System.Globalization.CultureInfo.InvariantCulture))
                .FirstOrDefault();
    }

    public sealed class Lines : ILoggerProvider
    {
        private readonly ConcurrentQueue<Line> _lines = new();

        public IReadOnlyList<Line> OfMapvolt =>
            [.. _lines.Where(l => l.Category.StartsWith("Mapvolt", StringComparison.Ordinal))];

        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _lines);

        public void Dispose() { }

        private sealed class Logger(string category, ConcurrentQueue<Line> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            ) =>
                lines.Enqueue(
                    new Line(category, logLevel, formatter(state, exception) + " " + exception)
                    {
                        Fields = state is IEnumerable<KeyValuePair<string, object?>> pairs ? [.. pairs] : [],
                    }
                );
        }
    }

    public static XElement Xml(string body) => XElement.Parse(body);
}
