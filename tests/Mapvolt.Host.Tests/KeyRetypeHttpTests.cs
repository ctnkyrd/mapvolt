using System.Text.RegularExpressions;
using System.Xml.Linq;
using Mapvolt.Core;
using Mapvolt.Testing;
using Microsoft.Extensions.Logging;
using Npgsql;
using Server = Mapvolt.Host.Tests.ConditionRefusedHttpTests.Server;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The integer key of a layer gets another type under a running server. When the reader can no longer take its bytes
/// apart, the map is 503, the source is not blamed in the health, and the loop inspects the layer again within one
/// pace of 5 s, which gives it its new facts. A key that only grows from integer to bigint is drawn on, and nothing is
/// inspected. The real PostGIS source, the WMS, the WFS and the health are wired as the host wires them, with the loop
/// on a clock that the test moves.
/// </summary>
public sealed class KeyRetypeHttpTests : IClassFixture<KeyRetypeHttpTests.Database>
{
    private const string Schema = "key_retype_tests";

    private const string Changed =
        "Source city, layer parcels: the table has changed since the configuration was loaded. "
        + "Ask the operator to check it.";

    private const string NoLongerFits =
        "Layer parcels no longer fits what was known of its table. It is inspected again.";

    private const string Ready = """{"status":"ready"}""";

    private const string Wms = "Mapvolt.Protocols.Wms.WmsHandler";
    private static readonly string Loop = typeof(SnapshotLoader).FullName!;
    private static readonly XNamespace Gml = "http://www.opengis.net/gml/3.2";

    /// <summary>The extent is given, so that the facts do not depend on statistics of a table that was rewritten.</summary>
    private static string Layer(string name) =>
        $"  {name}: {{ source: city, table: {Schema}.{name}, extent: [32, 39.5, 33.5, 40.5], "
        + """styles: { default: { rules: [ { fill: "#1040c0" } ] } } }""";

    private static readonly string Document = $$"""
        version: 1
        limits: { deadline: 3s }
        sources:
          city: { type: postgis, connection: "env:{{TestDatabase.Variable}}" }
        layers:
        {{Layer("parcels")}}
        {{Layer("spare")}}
        """;

    private const string GetMap =
        "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=parcels&STYLES=&CRS=EPSG:3857"
        + "&BBOX=3640000,4844000,3651000,4858000&WIDTH=64&HEIGHT=64&FORMAT=image/png";

    private const string GetFeature = "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=parcels";

    /// <summary>Two squares side by side with keys 1 and 2 that cover the map, and a point of another layer.</summary>
    private static Task CreateAsync() =>
        Database.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Schema}.parcels, {Schema}.spare;
            CREATE TABLE {Schema}.parcels (id int PRIMARY KEY, kind text, geom geometry(Polygon, 4326));
            INSERT INTO {Schema}.parcels VALUES
              (1, 'a', 'SRID=4326;POLYGON((32 39.5, 32.75 39.5, 32.75 40.5, 32 40.5, 32 39.5))'),
              (2, 'b', 'SRID=4326;POLYGON((32.75 39.5, 33.5 39.5, 33.5 40.5, 32.75 40.5, 32.75 39.5))');
            CREATE TABLE {Schema}.spare (id int PRIMARY KEY, geom geometry(Point, 4326));
            INSERT INTO {Schema}.spare VALUES (1, 'SRID=4326;POINT(32.5 40)');
            """
        );

    /// <summary>A pixel in each square is painted: the map is no empty picture.</summary>
    private static void AssertDrawn(ConditionRefusedHttpTests.Answer map)
    {
        Assert.True(map.Status == 200, $"GetMap: {map}");
        using var picture = SkiaSharp.SKBitmap.Decode(map.Bytes);
        Assert.Equal((255, 255), (picture.GetPixel(10, 32).Alpha, picture.GetPixel(54, 32).Alpha));
    }

    private static string ServiceException(string xml) =>
        XDocument.Parse(xml).Root!.Elements().Single(e => e.Name.LocalName == "ServiceException").Value.Trim();

    private static async Task AssertHealthAsync(Server host, string expected)
    {
        var health = await host.GetAsync("/health/ready");
        Assert.Equal((200, expected), (health.Status, health.Text));
    }

    private static (LogLevel Level, string Category, string Text, Exception? Error)[] Lines(
        Server host,
        int from,
        string category,
        LogLevel? level = null
    ) => [.. host.Log.Lines[from..].Where(l => l.Category == category && (level is null || l.Level == level))];

    private static IEnumerable<Exception> Chain(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
        {
            yield return error;
        }
    }

    /// <summary>The loop rests 5 s from the end of its first round, at 0 s, and then inspects the layer.</summary>
    private static async Task RoundAsync(Server host, Func<bool> done, string what)
    {
        await LoopRig.UntilAsync(() => host.Clock.Waits.Contains(SnapshotLoader.RetryEvery), "the loop is woken");
        host.Clock.Advance(SnapshotLoader.RetryEvery);
        await LoopRig.UntilAsync(done, what);
    }

    [Fact]
    public async Task An_integer_key_that_becomes_text_is_503_until_the_round_gives_its_new_facts()
    {
        await CreateAsync();
        await using var host = await Server.StartAsync(Document);
        AssertDrawn(await host.GetAsync(GetMap));
        var before = host.State.Current;

        await Database.RunAsync($"ALTER TABLE {Schema}.parcels ALTER COLUMN id TYPE text USING lpad(id::text, 4, '0')");
        var mark = host.Log.Lines.Length;
        var stale = await host.GetAsync(GetMap);

        Assert.True(stale.Status == 503, $"GetMap after the key became text: {stale}");
        Assert.Equal(["5"], stale.Values("Retry-After"));
        Assert.Equal(["no-store"], stale.Values("Cache-Control"));
        // The cause is kept for the log, so the client gets the id of the request that the warning names.
        Assert.Matches($"^{Regex.Escape(Changed)} Request id: [^ ]+$", ServiceException(stale.Text));
        var warning = Assert.Single(Lines(host, mark, Wms, LogLevel.Warning));
        var cast = Assert.Single(Chain(warning.Error).OfType<InvalidCastException>());
        Assert.Contains("column id as text", cast.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(host.Log.Lines[mark..], l => l.Level >= LogLevel.Error);
        Assert.True(host.State.Works("city"));
        await AssertHealthAsync(host, Ready);

        // A page turns the key into text in the statement, so it reads on with the new values.
        var page = await host.GetAsync(GetFeature);
        Assert.True(page.Status == 200, $"GetFeature after the key became text: {page}");
        Assert.Equal(
            ["parcels.0001", "parcels.0002"],
            XDocument
                .Parse(page.Text)
                .Root!.Elements()
                .Where(e => e.Name.LocalName == "member")
                .Select(m => m.Elements().Single().Attribute(Gml + "id")?.Value)
                .Order()
        );
        await AssertHealthAsync(host, Ready);

        await RoundAsync(host, () => !ReferenceEquals(before, host.State.Current), "parcels with its new facts");
        Assert.Equal([0.0, 5.0], host.InspectedAt("parcels"));
        Assert.Equal([(LogLevel.Information, NoLongerFits)], Lines(host, mark, Loop).Select(l => (l.Level, l.Text)));
        Assert.Equal(
            AttributeType.Text,
            host.State.Current!.Layers["parcels"].Facts.Columns.Single(c => c.Name == "id").Type
        );
        // Not the same bytes: the squares share an edge, and the order of a text key is its hash, not its value.
        AssertDrawn(await host.GetAsync(GetMap));
        await AssertHealthAsync(host, Ready);
    }

    /// <summary>
    /// The reader takes a bigint apart as well as an integer, so the map is the same and no layer is stale. The test
    /// wakes the loop itself for another layer, so that a round surely runs, and sees that the round leaves parcels
    /// alone.
    /// </summary>
    [Fact]
    public async Task An_integer_key_that_becomes_bigint_is_drawn_on_and_not_inspected_again()
    {
        await CreateAsync();
        await using var host = await Server.StartAsync(Document);
        var drawn = await host.GetAsync(GetMap);
        AssertDrawn(drawn);
        var before = host.State.Current;
        var mark = host.Log.Lines.Length;

        await Database.RunAsync($"ALTER TABLE {Schema}.parcels ALTER COLUMN id TYPE int8");
        var again = await host.GetAsync(GetMap);

        AssertDrawn(again);
        Assert.Equal(drawn.Bytes, again.Bytes);
        Assert.Empty(Lines(host, mark, Wms, LogLevel.Warning));
        await AssertHealthAsync(host, Ready);

        host.State.LayerStale("spare");
        await RoundAsync(host, () => host.InspectedAt("spare").Length == 2, "spare is inspected again");
        // Until that round is over. The name stays pending, so the clock is not moved again.
        host.State.LayerStale("spare");
        await LoopRig.UntilAsync(() => host.Clock.Waits.Contains(SnapshotLoader.RetryEvery), "the end of the round");

        Assert.Equal([0.0, 5.0], host.InspectedAt("spare"));
        Assert.Equal([0.0], host.InspectedAt("parcels"));
        Assert.Equal(
            ["Layer spare no longer fits what was known of its table. It is inspected again."],
            Lines(host, mark, Loop).Select(l => l.Text)
        );
        Assert.Same(before, host.State.Current);
        AssertDrawn(await host.GetAsync(GetMap));
        await AssertHealthAsync(host, Ready);
    }

    /// <summary>The schema of these tests, made before the first and dropped after the last.</summary>
    public sealed class Database : IAsyncLifetime
    {
        private const long RunLock = 7_203_114_016;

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
}
