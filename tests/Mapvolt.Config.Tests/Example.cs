namespace Mapvolt.Config.Tests;

/// <summary>The complete example of section 1.1 of the specification.</summary>
internal static class Example
{
    public const string Text = """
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

    /// <summary>The columns the example needs, per table.</summary>
    public static readonly (string Table, (string Name, Core.AttributeType Type)[] Columns)[] Tables =
    [
        ("cadastre.parcels", [("status", Core.AttributeType.Text)]),
        ("osm.roads", [("tunnel", Core.AttributeType.Boolean), ("class", Core.AttributeType.Text)]),
        (
            "transit.stops",
            [
                ("stop_code", Core.AttributeType.Text),
                ("name", Core.AttributeType.Text),
                ("opened_at", Core.AttributeType.Date),
            ]
        ),
    ];
}
