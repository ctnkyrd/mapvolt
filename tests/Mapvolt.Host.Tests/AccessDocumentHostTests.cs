using System.Collections.Frozen;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Projection;
using static Mapvolt.Host.Tests.AccessHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// From the text of a document to what a client sees: the document is read and compiled by the loader, its snapshot
/// is activated in a running host, and the WMS and the WFS answer by the rights the text gives. No database: the
/// loader's tables answer from <see cref="LoopRig"/>, and a hidden layer never reaches a source.
/// </summary>
[Trait("Package", "Access")]
public sealed partial class AccessDocumentHostTests
{
    /// <summary>
    /// Without a key only roads; surveyors also see parcels, but only on a map; planning sees all three in both services.
    /// </summary>
    private const string CityMaps = """
        version: 1
        server:
          title: City maps
        sources:
          city: { type: postgis, connection: "env:LOOP_NOT_USED" }
        clients:
          planning: {}
          surveyors: {}
        layers:
          roads:
            source: city
            table: osm.roads
            access: { public: all }
          parcels:
            source: city
            table: cadastre.parcels
            access: { surveyors: map, planning: all }
          permits:
            source: city
            table: planning.building_permits
            access: { planning: all }
        """;

    private const string WmsCapabilities111 = "/wms?SERVICE=WMS&VERSION=1.1.1&REQUEST=GetCapabilities";

    private static string GetMap(string layers) =>
        $"/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS={layers}&STYLES=&CRS=EPSG:3857"
        + "&BBOX=3600000,4800000,3600256,4800256&WIDTH=64&HEIGHT=64&FORMAT=image/png";

    private static readonly Crs Mercator = new ClosedFormProjection().Resolve("EPSG:3857");

    /// <summary>Every table has polygons in <c>geom</c>, a key <c>id</c> and <c>cls</c>, so both protocols offer every layer.</summary>
    private static Task<LayerFacts> Polygons(LayerDefinition _) =>
        Task.FromResult(
            new LayerFacts(
                Mercator,
                GeometryKind.Polygon,
                ["id"],
                true,
                1000,
                new Box(3600000, 4800000, 3600256, 4800256),
                null,
                [new AttributeColumn("id", AttributeType.Int64), new AttributeColumn("cls", AttributeType.Int32)],
                [],
                "geom"
            )
        );

    private static async Task<Snapshot> CompiledAsync(
        string document,
        Func<LayerDefinition, Task<LayerFacts>>? answer = null
    )
    {
        var parsed = ConfigurationDocument.Parse(document);
        Assert.True(parsed.IsValid, "The document is refused:\n" + string.Join("\n", parsed.Errors));
        await using var rig = await LoadRig.StartAsync(document, answer: answer ?? Polygons);
        return rig.State.Current ?? throw new InvalidOperationException("The loader activated nothing.");
    }

    private static string[] WmsNames(Answer answer)
    {
        Assert.True(answer.Status == 200, answer.ToString());
        return
        [
            .. XDocument
                .Parse(answer.Body)
                .Descendants()
                .Where(e => e.Name.LocalName == "Layer" && e.Parent?.Name.LocalName == "Layer")
                .Select(e => e.Elements().Single(n => n.Name.LocalName == "Name").Value),
        ];
    }

    private static string[] WfsNames(Answer answer)
    {
        Assert.True(answer.Status == 200, answer.ToString());
        return
        [
            .. XDocument
                .Parse(answer.Body)
                .Descendants()
                .Where(e => e.Name.LocalName == "FeatureType")
                .Select(e => e.Elements().Single(n => n.Name.LocalName == "Name").Value.Split(':')[^1]),
        ];
    }

    // ---- without clients: as before ----

    /// <summary>
    /// What the reader gave every document before it knew clients: <c>public: all</c> in each layer, in a map of its own,
    /// and no client. Built from the contract, not taken from the reader.
    /// </summary>
    private static Snapshot AsBefore(Snapshot snapshot)
    {
        LayerDefinition Open(LayerDefinition d) =>
            d with
            {
                Access = new Dictionary<string, LayerRights> { ["public"] = LayerRights.All }.ToFrozenDictionary(
                    StringComparer.Ordinal
                ),
            };
        CompiledLayer[] drawn = [.. snapshot.InOrder.Select(l => l with { Definition = Open(l.Definition) })];
        return snapshot with
        {
            InOrder = [.. drawn],
            Layers = drawn.ToFrozenDictionary(l => l.Definition.Name, StringComparer.Ordinal),
            Unavailable = [.. snapshot.Unavailable.Select(l => l with { Definition = Open(l.Definition) })],
            Clients = FrozenSet<string>.Empty,
        };
    }

    /// <summary>The time a step took, in <c>Server-Timing</c>; the only part of an answer that differs from run to run.</summary>
    [GeneratedRegex(@"dur=[0-9.]+")]
    private static partial Regex Duration();

    /// <summary>The answer as it came over the wire, on a connection of its own, without the times in its head.</summary>
    private static async Task<string> RawAsync(AccessHost host, string method, string target)
    {
        var ct = TestContext.Current.CancellationToken;
        using var socket = new TcpClient();
        await socket.ConnectAsync("127.0.0.1", host.Port, ct);
        var stream = socket.GetStream();
        var request = $"{method} {target} HTTP/1.1\r\nHost: maps.example.org\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.Latin1.GetBytes(request), ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        using var all = new MemoryStream();
        await stream.CopyToAsync(all, limit.Token);
        var raw = Encoding.Latin1.GetString(all.ToArray());
        var end = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(end > 0, $"No complete answer to {method} {target}: {raw}");
        var head = raw[..end]
            .Split("\r\n")
            .Where(l => !l.StartsWith("Date: ", StringComparison.Ordinal))
            .Select(l => Duration().Replace(l, "dur=(time)"));
        return string.Join("\r\n", head) + raw[end..];
    }

    private static readonly string[] Targets =
    [
        WmsCapabilities,
        WmsCapabilities111,
        "/wms",
        "/wms?SERVICE=WMS&REQUEST=GetMap",
        GetMap("nope"),
        GetMap("lakes,nope"),
        GetMap("lakes"),
        GetMap("Lakes"),
        "/",
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_document_without_clients_answers_a_request_without_Authorization_byte_for_byte_as_before(
        bool keyFile
    )
    {
        var compiled = await CompiledAsync(LoopRig.Document);
        Assert.Empty(compiled.Clients);
        Assert.All(compiled.InOrder, l =>
            Assert.Equal([KeyValuePair.Create("public", LayerRights.All)], l.Definition.Access)
        );
        var before = AsBefore(compiled);
        await using var host = await StartAsync(withKeys: keyFile);

        host.Activate(compiled);
        Assert.Equal(["lakes", "parks", "roads"], WmsNames(await host.GetAsync(WmsCapabilities)));
        Assert.Equal(["lakes", "parks", "roads"], WfsNames(await host.GetAsync(WfsCapabilities)));
        foreach (var method in new[] { "GET", "HEAD" })
        {
            foreach (var target in Targets)
            {
                host.Activate(compiled);
                var now = await RawAsync(host, method, target);
                host.Activate(before);
                var then = await RawAsync(host, method, target);

                Assert.True(then == now, $"{method} {target}:\nbefore:\n{then}\n\nnow:\n{now}");
            }
        }
    }

    // ---- with clients: from the text to what a client sees ----

    [Fact]
    public async Task Each_client_sees_in_each_service_the_layers_that_its_rights_allow()
    {
        var compiled = await CompiledAsync(CityMaps);
        await using var host = await StartAsync();
        host.Activate(compiled);
        var (planning, surveyors) = (Bearer(host.PlanningKey), Basic(host.SurveyorsKey));

        Assert.Equal(["roads"], WmsNames(await host.GetAsync(WmsCapabilities)));
        Assert.Equal(["roads", "parcels"], WmsNames(await host.GetAsync(WmsCapabilities, surveyors)));
        Assert.Equal(["roads", "parcels", "permits"], WmsNames(await host.GetAsync(WmsCapabilities, planning)));
        Assert.Equal(["roads"], WfsNames(await host.GetAsync(WfsCapabilities)));
        Assert.Equal(["roads"], WfsNames(await host.GetAsync(WfsCapabilities, surveyors)));
        Assert.Equal(["roads", "parcels", "permits"], WfsNames(await host.GetAsync(WfsCapabilities, planning)));
    }

    [Fact]
    public async Task A_layer_that_the_text_restricts_answers_like_a_layer_that_does_not_exist()
    {
        var compiled = await CompiledAsync(CityMaps);
        await using var host = await StartAsync();
        host.Activate(compiled);
        var surveyors = Basic(host.SurveyorsKey);

        var anonymous = await host.GetAsync(GetMap("permits"));
        var hidden = await host.GetAsync(GetMap("permits"), surveyors);
        var missing = await host.GetAsync(GetMap("nope"), surveyors);
        var feature = await host.GetAsync(
            "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=parcels",
            surveyors
        );
        var unknown = await host.GetAsync(
            "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=nope",
            surveyors
        );

        Assert.Equal(401, anonymous.Status);
        Assert.Equal((missing.Status, missing.Body.Replace("nope", "permits")), (hidden.Status, hidden.Body));
        Assert.Contains("LayerNotDefined", hidden.Body, StringComparison.Ordinal);
        Assert.Equal((unknown.Status, unknown.Body.Replace("nope", "parcels")), (feature.Status, feature.Body));
        Assert.Equal(400, feature.Status);
    }

    /// <summary>
    /// The layer permits lies far from the others. In every system the box around all layers is that of the layers a
    /// client sees, and a map of permits is refused like one of a layer that does not exist.
    /// </summary>
    [Theory]
    [InlineData("1.3.0", "CRS", new[] { "EPSG:3857", "EPSG:4326", "CRS:84" })]
    [InlineData("1.1.1", "SRS", new[] { "EPSG:3857", "EPSG:4326" })]
    public async Task A_restricted_layer_shows_in_no_coordinate_system(string version, string name, string[] systems)
    {
        var far = new Box(-9000000, -4000000, -8000000, -3000000);
        var compiled = await CompiledAsync(CityMaps, async layer =>
            layer.Name == "permits" ? await Polygons(layer) with { Extent = far } : await Polygons(layer)
        );
        await using var host = await StartAsync();
        host.Activate(compiled);
        var surveyors = Basic(host.SurveyorsKey);

        var seen = await Boxes(surveyors);
        var all = await Boxes(Bearer(host.PlanningKey));

        Assert.Equal(systems, seen[0].Keys);
        Assert.Equal(seen[1], seen[0]); // the root and roads
        Assert.All(systems, system => Assert.NotEqual(all[1][system], all[0][system]));
        foreach (var system in systems)
        {
            var map =
                $"/wms?SERVICE=WMS&VERSION={version}&REQUEST=GetMap&LAYERS=permits&STYLES=&{name}={system}"
                + "&BBOX=30,30,31,31&WIDTH=64&HEIGHT=64&FORMAT=image/png";
            var hidden = await host.GetAsync(map, surveyors);
            var missing = await host.GetAsync(map.Replace("permits", "nope"), surveyors);

            Assert.Contains("LayerNotDefined", hidden.Body, StringComparison.Ordinal);
            Assert.Equal((missing.Status, missing.Body.Replace("nope", "permits")), (hidden.Status, hidden.Body));
        }

        // Of each layer in the order of the document, the root first.
        async Task<Dictionary<string, string>[]> Boxes(string key)
        {
            var answer = await host.GetAsync($"/wms?SERVICE=WMS&VERSION={version}&REQUEST=GetCapabilities", key);
            return
            [
                .. XDocument
                    .Parse(answer.Body)
                    .Descendants()
                    .Where(e => e.Name.LocalName == "Layer")
                    .Select(layer =>
                        layer
                            .Elements()
                            .Where(e => e.Name.LocalName == "BoundingBox")
                            .ToDictionary(b => b.Attribute(name)!.Value, b => string.Join(' ', b.Attributes().Skip(1)))
                    ),
            ];
        }
    }

    /// <summary>The key file names the client planning. The layer for Planning is not its layer.</summary>
    [Fact]
    public async Task A_client_in_other_letters_is_another_client_from_the_text_to_the_answer()
    {
        var compiled = await CompiledAsync(
            CityMaps
                .Replace("  surveyors: {}\n", "  Planning: {}\n", StringComparison.Ordinal)
                .Replace("{ surveyors: map, planning: all }", "{ Planning: all }", StringComparison.Ordinal)
        );
        await using var host = await StartAsync();
        host.Activate(compiled);
        var planning = Bearer(host.PlanningKey);

        Assert.Equal(["Planning", "planning"], compiled.Clients.Order(StringComparer.Ordinal));
        Assert.Equal(["roads", "permits"], WmsNames(await host.GetAsync(WmsCapabilities, planning)));
        Assert.Equal(["roads", "permits"], WfsNames(await host.GetAsync(WfsCapabilities, planning)));
    }

    [Fact]
    public async Task The_load_names_the_public_layers_of_the_text()
    {
        var parsed = ConfigurationDocument.Parse(CityMaps);
        Assert.True(parsed.IsValid, "The document is refused:\n" + string.Join("\n", parsed.Errors));

        await using var rig = await LoadRig.StartAsync(CityMaps, answer: Polygons);

        Assert.Contains(rig.Lines, l => l.Text == "Public layers: roads (1 of 3)");
    }
}
