using System.Text.RegularExpressions;
using System.Xml.Linq;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The schema <c>wfs_host_tests</c> for the tests of <c>/wfs</c> in the started program: created before the first test
/// of the collection, dropped after the last one. An advisory lock keeps a second run from dropping it meanwhile.
/// </summary>
public sealed class WfsHostDatabase : IAsyncLifetime
{
    public const string Collection = "WFS in the started program";
    public const string Schema = "wfs_host_tests";
    private const long RunLock = 7203114011;

    // Five roads, and 10,000 points with a label of 300 letters: a page of several MB, more than any socket buffers.
    private const string Seed = $"""
        SET statement_timeout = '60s';
        DROP SCHEMA IF EXISTS {Schema} CASCADE;
        CREATE SCHEMA {Schema};
        CREATE TABLE {Schema}.roads (id integer PRIMARY KEY, name text NOT NULL, lanes smallint,
            geom geometry(LineString, 3857));
        INSERT INTO {Schema}.roads SELECT i, 'Road ' || i, i % 3 + 1,
            ST_SetSRID(ST_MakeLine(ST_MakePoint(i * 1000, 0), ST_MakePoint(i * 1000, 5000)), 3857)
            FROM generate_series(1, 5) i;
        CREATE TABLE {Schema}.many (id integer PRIMARY KEY, label text NOT NULL, geom geometry(Point, 3857));
        INSERT INTO {Schema}.many SELECT i, repeat(chr(97 + i % 26), 300),
            ST_SetSRID(ST_MakePoint(i % 100 * 1000, i / 100 * 1000), 3857) FROM generate_series(1, 10000) i;
        ANALYZE {Schema}.many;
        """;

    private NpgsqlConnection? _run;

    public async ValueTask InitializeAsync()
    {
        var text = Environment.GetEnvironmentVariable(TestDatabase.Variable);
        if (string.IsNullOrEmpty(text))
        {
            return; // every test that needs the database skips
        }
        _run = await OpenAsync();
        await RunAsync($"SET lock_timeout = '10min'; SELECT pg_advisory_lock({RunLock})", _run);
        await RunAsync(Seed);
    }

    public async ValueTask DisposeAsync()
    {
        if (_run is not null)
        {
            await RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE");
            await _run.DisposeAsync(); // ends the session and with it the advisory lock
        }
    }

    public static async Task RunAsync(string sql, NpgsqlConnection? on = null)
    {
        await using var own = on is null ? await OpenAsync() : null;
        await using var command = new NpgsqlCommand(sql, on ?? own) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The first column of every row, as PostgreSQL writes it as text.</summary>
    public static async Task<List<string>> ReadAsync(string sql)
    {
        await using var connection = await OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetValue(0).ToString()!);
        }
        return values;
    }

    /// <summary>Holds the table so that every query on it waits, until the connection is disposed.</summary>
    public static async Task<NpgsqlConnection> LockAsync(string table)
    {
        var holder = await OpenAsync();
        await holder.BeginTransactionAsync();
        await RunAsync($"LOCK TABLE {Schema}.{table} IN ACCESS EXCLUSIVE MODE", holder);
        return holder;
    }

    // No pool: closing ends the session, its transaction and its locks.
    private static async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(TestDatabase.ConnectionString() + ";Pooling=false");
        await connection.OpenAsync();
        return connection;
    }
}

[CollectionDefinition(WfsHostDatabase.Collection)]
public sealed class WfsHostCollection : ICollectionFixture<WfsHostDatabase>;

/// <summary>The program with the layers of <see cref="WfsHostDatabase"/>, and what the tests ask it.</summary>
internal static partial class WfsHost
{
    public static readonly XNamespace Wfs = "http://www.opengis.net/wfs/2.0";
    public static readonly XNamespace Ows = "http://www.opengis.net/ows/1.1";
    public static readonly XNamespace Gml = "http://www.opengis.net/gml/3.2";
    public static readonly XNamespace XLink = "http://www.w3.org/1999/xlink";
    public static readonly XNamespace Xsd = "http://www.w3.org/2001/XMLSchema";

    /// <summary>Section 1.2: the default of <c>wfs.namespace</c>.</summary>
    public static readonly XNamespace Features = "urn:mapvolt:features";

    public const string Capabilities = "/wfs?SERVICE=WFS&REQUEST=GetCapabilities";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static string Page(string layer, string more = "") =>
        $"/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:{layer}{more}";

    public static string Describe(string layer) =>
        $"/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType&TYPENAMES=mapvolt:{layer}";

    /// <param name="top">Lines at the top of the document, such as <c>server:</c> or <c>limits:</c>.</param>
    /// <param name="layers">More layers, each line indented by two spaces.</param>
    public static Task<HostProcess> StartAsync(
        string top = "",
        string layers = "",
        IReadOnlyDictionary<string, string>? environment = null
    )
    {
        TestDatabase.ConnectionString(); // skips without a database
        var document = $$"""
            version: 1
            {{top}}
            sources:
              db: { type: postgis, connection: "env:{{TestDatabase.Variable}}" }
            layers:
              roads: { source: db, table: {{WfsHostDatabase.Schema}}.roads }
              many: { source: db, table: {{WfsHostDatabase.Schema}}.many }
            {{layers}}
            """;
        return HostProcess.StartAsync(document, environment ?? new Dictionary<string, string>());
    }

    public static async Task<(int Status, string Body, HttpResponseMessage Answer)> GetAsync(
        HostProcess host,
        string path,
        string? hostHeader = null,
        string? origin = null,
        HttpMethod? method = null
    )
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        request.Headers.Host = hostHeader;
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }
        var answer = await host.Client.SendAsync(request, Ct);
        return ((int)answer.StatusCode, await answer.Content.ReadAsStringAsync(Ct), answer);
    }

    /// <summary>The body as XML, after the status was checked: 404 means that nothing answers at <c>/wfs</c>.</summary>
    public static XElement Xml(int status, string body, int expected, string path)
    {
        Assert.True(status == expected, $"{status} instead of {expected} for {path}\n{body}");
        return XElement.Parse(body);
    }

    public static (string Code, string? Locator, string Text) Error(XElement report)
    {
        Assert.Equal(Ows + "ExceptionReport", report.Name);
        var exception = report.Element(Ows + "Exception")!;
        return (
            exception.Attribute("exceptionCode")!.Value,
            exception.Attribute("locator")?.Value,
            exception.Element(Ows + "ExceptionText")!.Value
        );
    }

    public static string? RequestId(string text) => RequestIdText().Match(text) is { Success: true } m ? m.Value : null;

    [GeneratedRegex(@"(?<=Request id: )[^\s<]+")]
    private static partial Regex RequestIdText();
}
