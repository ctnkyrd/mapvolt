using Mapvolt.Core;
using Mapvolt.Projection;
using static Mapvolt.Host.Tests.AccessHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A layer that a client may not see looks like a layer that does not exist, also while its source is refused: the
/// outage must not tell such a client that the layer is there.
/// </summary>
[Trait("Package", "Access")]
public sealed class RefusalAccessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Without a key only roads; surveyors also see parcels, but only on a map; planning sees all three.</summary>
    private const string CityMaps = """
        version: 1
        sources:
          city: { type: postgis, connection: "env:LOOP_NOT_USED" }
        clients:
          planning: {}
          surveyors: {}
        layers:
          roads: { source: city, table: osm.roads, access: { public: all } }
          parcels: { source: city, table: cadastre.parcels, access: { surveyors: map, planning: all } }
          permits: { source: city, table: planning.building_permits, access: { planning: all } }
        """;

    private static string GetMap(string layers) =>
        $"/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS={layers}&STYLES=&CRS=EPSG:3857"
        + "&BBOX=3600000,4800000,3600256,4800256&WIDTH=64&HEIGHT=64&FORMAT=image/png";

    private static string GetFeature(string layer) =>
        $"/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES={layer}";

    private static Task<LayerFacts> Polygons(LayerDefinition _) =>
        Task.FromResult(
            new LayerFacts(
                new ClosedFormProjection().Resolve("EPSG:3857"),
                GeometryKind.Polygon,
                ["id"],
                true,
                1000,
                new Box(3600000, 4800000, 3600256, 4800256),
                null,
                [new AttributeColumn("id", AttributeType.Int64)],
                [],
                "geom"
            )
        );

    [Fact]
    public async Task A_hidden_layer_of_a_refused_source_answers_like_a_layer_that_does_not_exist()
    {
        Snapshot compiled;
        await using (var load = await LoadRig.StartAsync(CityMaps, answer: Polygons))
        {
            compiled = load.State.Current!;
        }
        await using var host = await StartAsync();
        host.Activate(compiled);
        var surveyors = Basic(host.SurveyorsKey);
        (string Target, string Name, string? Who)[] asks =
        [
            (GetMap("permits"), "permits", null),
            (GetMap("permits"), "permits", surveyors),
            (GetFeature("parcels"), "parcels", surveyors),
            (GetFeature("permits"), "permits", surveyors),
            (GetFeature("permits"), "permits", null),
        ];
        var before = new List<Answer>();
        foreach (var (target, _, who) in asks)
        {
            before.Add(await host.GetAsync(target, who));
        }

        host.State.SourceSilent("city");
        Assert.True(host.State.Refuse("city"));

        for (var i = 0; i < asks.Length; i++)
        {
            var (target, name, who) = asks[i];
            var now = await host.GetAsync(target, who);
            var missing = await host.GetAsync(target.Replace(name, "nope", StringComparison.Ordinal), who);
            var shown = $"{target} {(who is null ? "without a key" : "as surveyors")}";
            Assert.True((before[i].Status, before[i].Body) == (now.Status, now.Body), $"{shown}: {before[i]}\n{now}");
            Assert.True(
                (missing.Status, missing.Body.Replace("nope", name, StringComparison.Ordinal))
                    == (now.Status, now.Body),
                $"{shown}: {missing}\n{now}"
            );
            Assert.Empty(now.Values("Retry-After"));
        }

        using var ready = await host.Client.GetAsync("/health/ready", Ct);
        Assert.Equal("""{"status":"degraded"}""", await ready.Content.ReadAsStringAsync(Ct));
    }
}
