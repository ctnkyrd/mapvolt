using System.Text.Json;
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

namespace Mapvolt.Host.Tests;

/// <summary>
/// A table whose columns have types that any role with CREATE on a schema can make under the names int4, json and
/// bool. Section 10 of the specification, under Types: such a type counts by its kind, so its value is a string in
/// every format, never a number or embedded JSON, and a condition on it never reaches PostgreSQL as a number. A class
/// of its own, so that no other test of the schema ever sees these types. The expected texts are PostgreSQL's text
/// of the values. The source is watched as the host watches it, so that the health and the stale layers can be seen.
/// </summary>
public sealed class BorrowedTypeNameHttpTests(WfsDatabase database) : IClassFixture<WfsDatabase>
{
    private const string Admin = "1,\"admin\":true";
    private const string Forged = "{\"a\":1},\"id\":\"forged\",\"b\":{\"c\":1}";

    private static readonly XNamespace _wfs = "http://www.opengis.net/wfs/2.0";
    private static readonly XNamespace _gml = "http://www.opengis.net/gml/3.2";
    private static readonly XNamespace _ows = "http://www.opengis.net/ows/1.1";
    private static readonly XNamespace _xsd = "http://www.w3.org/2001/XMLSchema";

    private readonly WfsDatabase _database = database;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Q(string request, string more = "") =>
        $"/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST={request}&TYPENAMES=mapvolt:spoofed{more}";

    private static string Equal(string column, string literal) =>
        "&FILTER="
        + Uri.EscapeDataString(
            "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\"><fes:PropertyIsEqualTo>"
                + $"<fes:ValueReference>{column}</fes:ValueReference><fes:Literal>{literal}</fes:Literal>"
                + "</fes:PropertyIsEqualTo></fes:Filter>"
        );

    private static async Task<(int Status, string Body)> GetAsync(Server server, string target)
    {
        using var response = await server.Client.GetAsync(target, Ct);
        Assert.False(response.Headers.Contains("Warning"), "the answer has a Warning header");
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<string> BodyAsync(Server server, string target)
    {
        var (status, body) = await GetAsync(server, target);
        Assert.True(status == 200, $"{status} for {target}\n{body}");
        return body;
    }

    private static List<string?> Ids(string body) =>
        [
            .. XElement
                .Parse(body)
                .Elements(_wfs + "member")
                .Select(member => member.Elements().Single().Attribute(_gml + "id")?.Value),
        ];

    /// <summary>Ready, no source down, no layer waiting for an inspection, and no line at Information or above.</summary>
    private static async Task AssertUndisturbedAsync(Server server)
    {
        var (status, body) = await GetAsync(server, "/health/ready");
        Assert.Equal((200, """{"status":"ready"}"""), (status, body));
        Assert.Empty(server.State.TakeStaleLayers());
        Assert.Empty(server.State.DownSources);
        Assert.DoesNotContain(server.Log.OfMapvolt, line => line.Level >= LogLevel.Information);
    }

    [Fact]
    public async Task GeoJSON_writes_the_values_of_borrowed_types_as_strings()
    {
        await using var server = await Server.StartAsync();

        var body = await BodyAsync(server, Q("GetFeature", "&OUTPUTFORMAT=application/geo%2Bjson"));

        using var json = JsonDocument.Parse(body);
        var feature = Assert.Single(json.RootElement.GetProperty("features").EnumerateArray());
        Assert.Equal("spoofed.1", feature.GetProperty("id").GetString());
        Assert.Equal(
            [
                ("id", JsonValueKind.Number, "1"), // the key, of pg_catalog.int4, stays a number
                ("n", JsonValueKind.String, Admin),
                ("j", JsonValueKind.String, Forged),
                ("b", JsonValueKind.String, "(x)"),
            ],
            feature
                .GetProperty("properties")
                .EnumerateObject()
                .Select(p =>
                    (
                        p.Name,
                        p.Value.ValueKind,
                        p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText()
                    )
                )
        );
        await AssertUndisturbedAsync(server);
    }

    [Fact]
    public async Task DescribeFeatureType_announces_borrowed_types_as_strings()
    {
        await using var server = await Server.StartAsync();

        var schema = XElement.Parse(await BodyAsync(server, Q("DescribeFeatureType")));

        Assert.Equal(
            [("n", "xsd:string"), ("j", "xsd:string"), ("b", "xsd:string")],
            schema
                .Descendants(_xsd + "element")
                .Where(e => e.Attribute("name")?.Value is "n" or "j" or "b")
                .Select(e => (e.Attribute("name")!.Value, e.Attribute("type")?.Value))
        );
        await AssertUndisturbedAsync(server);
    }

    [Fact]
    public async Task GML_holds_the_texts_of_borrowed_types()
    {
        await using var server = await Server.StartAsync();

        var page = XElement.Parse(await BodyAsync(server, Q("GetFeature")));

        var feature = Assert.Single(page.Elements(_wfs + "member")).Elements().Single();
        Assert.Equal("spoofed.1", feature.Attribute(_gml + "id")?.Value);
        Assert.Equal(
            [("n", Admin), ("j", Forged), ("b", "(x)")],
            feature
                .Elements()
                .Where(e => e.Name.LocalName is "n" or "j" or "b")
                .Select(e => (e.Name.LocalName, e.Value))
        );
        await AssertUndisturbedAsync(server);
    }

    /// <summary>
    /// A number for an enum named int4 is text, so it finds no row and the whole text finds the row. Were it sent as a
    /// number, PostgreSQL would have no operator for it, and the layer would count as changed on every request.
    /// </summary>
    [Fact]
    public async Task A_filter_on_an_enum_named_int4_compares_text_and_leaves_the_layer_and_the_health_alone()
    {
        await using var server = await Server.StartAsync();

        for (var i = 0; i < 3; i++)
        {
            Assert.Empty(Ids(await BodyAsync(server, Q("GetFeature", Equal("n", "1")))));
            Assert.Equal(["spoofed.1"], Ids(await BodyAsync(server, Q("GetFeature", Equal("n", Admin)))));
        }

        await AssertUndisturbedAsync(server);
    }

    [Fact]
    public async Task A_filter_on_a_composite_named_bool_is_refused_and_leaves_the_layer_and_the_health_alone()
    {
        await using var server = await Server.StartAsync();

        for (var i = 0; i < 3; i++)
        {
            var (status, body) = await GetAsync(server, Q("GetFeature", Equal("b", "x")));

            Assert.True(status == 400, $"{status}\n{body}");
            Assert.DoesNotContain(WfsDatabase.Schema, body, StringComparison.Ordinal);
            var exception = XElement.Parse(body).Element(_ows + "Exception")!;
            Assert.Equal(
                ("InvalidParameterValue", "filter"),
                (exception.Attribute("exceptionCode")?.Value, exception.Attribute("locator")?.Value)
            );
            Assert.Contains(
                "column b cannot be compared",
                exception.Element(_ows + "ExceptionText")?.Value,
                StringComparison.Ordinal
            );
        }

        await AssertUndisturbedAsync(server);
    }

    /// <summary>The real source, Engine, WFS handler and health in a Kestrel on a free port, with the source watched.</summary>
    private sealed class Server : IAsyncDisposable
    {
        private readonly PostGisSources _sources;
        private readonly CpuSlots _slots = new(4);
        private readonly WebApplication _app;

        private Server(Snapshot snapshot, PostGisSources sources, IProjection projection)
        {
            _sources = sources;
            State.Activate(snapshot);
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.WebHost.UseSetting(WebHostDefaults.HttpPortsKey, "");
            builder.Logging.ClearProviders().AddProvider(Log).SetMinimumLevel(LogLevel.Information);
            builder.Services.AddSingleton<ISnapshotProvider>(State);
            builder.Services.AddSingleton(
                new FeatureReader(new ObservedSources(sources, State), projection, new MemoryBudget(1L << 32), _slots)
            );
            builder.Services.AddSingleton(projection);
            _app = builder.Build();
            Health.Map(_app, State);
            _app.MapWfs(new WfsOptions { PublicAddress = (_, _) => WfsOverDatabase.Address });
            _app.Start();
            Client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
        }

        public HttpClient Client { get; }
        public ServerState State { get; } = new();
        public WfsOverDatabase.Lines Log { get; } = new();

        public static async Task<Server> StartAsync()
        {
            TestDatabase.ConnectionString();
            await WfsDatabase.RunAsync(
                $$"""
                DROP TABLE IF EXISTS {{WfsDatabase.Schema}}.spoofed;
                DROP TYPE IF EXISTS {{WfsDatabase.Schema}}.int4, {{WfsDatabase.Schema}}.json, {{WfsDatabase.Schema}}.bool;
                CREATE TYPE {{WfsDatabase.Schema}}.int4 AS ENUM ('1,"admin":true');
                CREATE TYPE {{WfsDatabase.Schema}}.json AS ENUM ('{"a":1},"id":"forged","b":{"c":1}');
                CREATE TYPE {{WfsDatabase.Schema}}.bool AS (a text);
                CREATE TABLE {{WfsDatabase.Schema}}.spoofed (id pg_catalog.int4 PRIMARY KEY, geom geometry(Point, 4326),
                  n {{WfsDatabase.Schema}}.int4, j {{WfsDatabase.Schema}}.json, b {{WfsDatabase.Schema}}.bool);
                INSERT INTO {{WfsDatabase.Schema}}.spoofed
                  VALUES (1, 'SRID=4326;POINT(29 41)', '1,"admin":true', '{"a":1},"id":"forged","b":{"c":1}', ROW('x'));
                """
            );
            var text = $"""
                version: 1
                sources:
                  db: {"{"} type: postgis, connection: "env:{TestDatabase.Variable}" {"}"}
                layers:
                {WfsOverDatabase.Layer("spoofed", "spoofed")}
                """;
            var document = ConfigurationDocument.Parse(text).Document ?? throw new InvalidOperationException(text);
            var projection = new ClosedFormProjection();
            var sources = new PostGisSources(
                document.Sources,
                ConnectionReference.Resolve,
                projection,
                PostGisLimits.From(document.Server.Limits)
            );
            var result = await SnapshotCompiler.CompileActiveAsync(document, 1, sources, projection, Ct);
            Assert.Empty(result.Misfits);
            Assert.Empty(result.Snapshot.Unavailable);
            return new Server(result.Snapshot, sources, projection);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
            await _sources.DisposeAsync();
            _slots.Dispose();
        }
    }
}
