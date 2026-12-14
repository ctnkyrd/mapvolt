using System.Xml.Linq;
using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>Criterion 4: the example of section 1.1 of the specification loads. The text is copied from there.</summary>
[Trait("Criterion", "4")]
public sealed class Criterion04_ExampleTests(TestDatabase database, Criterion04_ExampleTests.Example example)
    : IClassFixture<Criterion04_ExampleTests.Example>
{
    public const string Document = """
        version: 1
        server:
          title: City maps
          public_url: https://maps.example.org/gis   # what Capabilities and "next" links contain
          trusted_proxies: [10.0.0.0/8]              # only these may send X-Forwarded-*
          cors: ["https://app.example.org"]          # or ["*"]; default: none
          crs: ["EPSG:5254", "EPSG:2320"]            # offered besides the defaults, see section 5
        wfs:
          namespace: https://maps.example.org/gis/features
        sources:
          city: { type: postgis, connection: "env:CITY_DB" }

        layers:
          parcels:
            title: Parcels
            source: city
            table: cadastre.parcels
            styles:
              default:
                opacity: 0.8
                rules:
                  - when: { status: disputed }
                    fill: "#d05040"
                    stroke: { color: "#602010", width: 1.5 }
                  - fill: "#b08060"
                    stroke: { color: "#604020", width: 1 }
              outline:
                rules:
                  - stroke: { color: "#604020", width: 1 }

          roads:
            source: city
            table: osm.roads
            filter: { tunnel: false }
            styles:
              default:
                rules:
                  - when: { class: motorway }
                    stroke: { color: "#f0a050", width: 5, casing: { color: "#804010", width: 1 } }
                  - when: { class: [primary, secondary] }
                    stroke: { color: "#f8e080", width: 3, casing: { color: "#808080", width: 1 } }
                  - when: { class: footway }
                    scale: { to: 10000 }
                    stroke: { color: "#a06060", width: 1, dash: [4, 3] }
                  - scale: { to: 50000 }
                    stroke: { color: "#ffffff", width: 2, casing: { color: "#a0a0a0", width: 1 } }

          stops:
            source: city
            table: transit.stops
            key: stop_code
            properties: [stop_code, name, opened_at]
            styles:
              default:
                rules:
                  - scale: { to: 25000 }
                    symbol: { shape: circle, size: 8, fill: "#2060c0", stroke: { color: "#ffffff", width: 1 } }
        """;

    public sealed class Example() : SharedServer(Document);

    [Fact]
    public async Task The_example_publishes_its_layers_and_styles()
    {
        var server = await StartAsync();

        var root = XDocument
            .Parse(
                await server.Client.GetStringAsync(
                    "/wms?REQUEST=GetCapabilities",
                    TestContext.Current.CancellationToken
                )
            )
            .Root!;

        var styles = root.Descendants(Wms.Namespace + "Layer")
            .Where(layer => layer.Element(Wms.Namespace + "Name") is not null)
            .ToDictionary(
                layer => layer.Element(Wms.Namespace + "Name")!.Value,
                layer => layer.Elements(Wms.Namespace + "Style").Select(s => s.Element(Wms.Namespace + "Name")!.Value)
            );
        Assert.Equal(["parcels", "roads", "stops"], styles.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["default", "outline"], styles["parcels"].Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Parcel (i, j) of the seed has its centre near (43 i + 21.5, 43 j + 21.5) from the south-west corner and its
    /// corners at most 9 units off. It is disputed if (7 i + 3 j + 100) % 11 is 0: so for (2, 6), not for (2, 2).
    /// Opacity 0.8 on white: 0.8 x colour + 51.
    /// </summary>
    [Fact]
    public async Task The_example_draws_parcels_with_the_colours_of_its_rules()
    {
        var server = await StartAsync();

        var map = await server.GetMapAsync(
            MapQuery.Of("parcels").Box(3600000, 4800000, 3601024, 4801024).Size(1024, 1024)
        );

        Assert.InRange(map[107, 1023 - 279].DistanceTo(new Pixel(217, 115, 102, 255)), 0, ExpectedPicture.Tolerance);
        Assert.InRange(map[107, 1023 - 107].DistanceTo(new Pixel(192, 153, 128, 255)), 0, ExpectedPicture.Tolerance);
    }

    private Task<TestServer> StartAsync()
    {
        System.Environment.SetEnvironmentVariable("CITY_DB", database.ConnectionString);
        return example.GetAsync(database);
    }
}
