using System.Collections.Frozen;
using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>A document with seven layers, five of them for WFS, and the same document during an outage.</summary>
internal static class Samples
{
    public static readonly Crs Mercator = new(
        "EPSG:3857",
        false,
        false,
        1,
        new Box(-20037508.342789244, -20037508.342789244, 20037508.342789244, 20037508.342789244)
    );
    public static readonly Crs Wgs84 = new("EPSG:4326", true, true, Math.PI / 180, new Box(-180, -90, 180, 90));
    public static readonly Crs Tm30 = new("EPSG:5254", true, false, 1, new Box(200_000, 3_900_000, 800_000, 4_700_000));

    private static readonly Box _world = new(-180, -90, 180, 90);

    private static readonly FrozenDictionary<string, LayerRights> _everyone = new Dictionary<string, LayerRights>
    {
        [LayerDefinition.Public] = LayerRights.All,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>The layers of <see cref="Full"/> that WFS offers, in the order of the document.</summary>
    public static readonly string[] Offered = ["lakes", "ponds", "parcels", "offices", "roads"];

    public static ServerSettings Server(
        string title = "City maps",
        string? featureNamespace = null,
        int pageFeatures = 10_000,
        string? publicUrl = null
    ) =>
        new(
            title,
            publicUrl is null ? null : new Uri(publicUrl),
            [],
            [],
            [],
            featureNamespace,
            new LimitSettings(TimeSpan.FromSeconds(10), 2_000_000, 128_000_000, pageFeatures, null)
        );

    /// <summary>Rivers are for WMS only. Notes have no key, so WFS cannot offer them.</summary>
    public static Snapshot Full() =>
        Snapshot(
            null,
            Layer("lakes", Mercator, new Box(26.5, 36.25, 30, 38)),
            Layer("rivers", Mercator, new Box(25, 35, 46, 43), services: LayerServices.Wms),
            Layer("ponds", Wgs84, new Box(-5.5, -4.25, 3, 2), title: "Ponds of the city", text: "Small water."),
            Layer("notes", Wgs84, new Box(1, 2, 3, 4), key: []),
            Layer("parcels", Tm30, new Box(28, 39, 29.125, 40)),
            Layer("offices", Wgs84, new Box(-170, -80, 170, 80), services: LayerServices.Wfs),
            Layer("roads", Mercator, new Box(27, 37, 45, 41))
        );

    public static Snapshot Snapshot(ServerSettings? server, params CompiledLayer[] layers) =>
        new(
            17,
            "digest",
            server ?? Server(),
            [Mercator, Tm30],
            [.. layers],
            layers.ToFrozenDictionary(layer => layer.Definition.Name, StringComparer.Ordinal)
        );

    /// <param name="geographic">Longitude first. Null: nobody knows where the rows are.</param>
    public static CompiledLayer Layer(
        string name,
        Crs? crs = null,
        Box? geographic = null,
        string? title = null,
        string text = "",
        ImmutableArray<string>? key = null,
        bool keyIsUnique = true,
        LayerServices services = LayerServices.Wms | LayerServices.Wfs
    )
    {
        crs ??= Wgs84;
        // Other numbers than the geographic box, so that a document with the wrong one is noticed.
        Box? stored =
            geographic is null ? null
            : crs.IsGeographic ? geographic
            : new Box(400_000, 4_200_000, 500_000, 4_300_000);
        return new CompiledLayer(
            new LayerDefinition(
                name,
                title ?? name,
                text,
                "city",
                name,
                null,
                null,
                [],
                null,
                null,
                services,
                null,
                null,
                OverviewMode.Auto,
                null,
                _everyone
            ),
            new LayerFacts(crs, GeometryKind.Polygon, key ?? ["id"], keyIsUnique, 1, stored, null, [], [], "geom"),
            "build",
            [],
            [],
            // As the compiler of the snapshot does it: without an extent it writes the world here.
            new LayerExtent(geographic ?? _world, [])
        );
    }

    /// <summary>The layer with everything that its schema shows.</summary>
    /// <param name="properties">Null: the document has no such list.</param>
    public static CompiledLayer Table(
        this CompiledLayer layer,
        AttributeColumn[] columns,
        GeometryKind? kind = GeometryKind.Polygon,
        bool multi = false,
        string[]? properties = null,
        string geometry = "geom"
    ) =>
        layer with
        {
            Definition = layer.Definition with { Properties = properties?.ToImmutableArray() },
            Facts = layer.Facts with
            {
                Columns = [.. columns],
                OnlyKind = kind,
                Multi = multi,
                GeometryColumn = geometry,
            },
        };

    /// <summary>The same document and revision while these layers cannot be read.</summary>
    public static Snapshot Without(this Snapshot full, string[] names, bool extentKnown = true)
    {
        var left = full.InOrder.Where(layer => !names.Contains(layer.Definition.Name)).ToArray();
        return full with
        {
            InOrder = [.. left],
            Layers = left.ToFrozenDictionary(layer => layer.Definition.Name, StringComparer.Ordinal),
            Unavailable =
            [
                .. full
                    .InOrder.Select(
                        (layer, index) =>
                            new UnavailableLayer(
                                index,
                                layer.Definition,
                                [],
                                extentKnown ? layer.Extent : null,
                                "Source city cannot be read at the moment."
                            )
                    )
                    .Where(layer => names.Contains(layer.Definition.Name)),
            ],
        };
    }
}
