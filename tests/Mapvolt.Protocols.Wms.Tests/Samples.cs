using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Net;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms.Tests;

internal static class Samples
{
    /// <summary>A GetMap that works, 1.3.0. The box is not square: 1,000 m to the east, 500 m to the north.</summary>
    public const string Map130 =
        "SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=parcels&STYLES=&CRS=EPSG:3857"
        + "&BBOX=3200000,4800000,3201000,4800500&WIDTH=400&HEIGHT=200&FORMAT=image/png";

    public const string Map111 =
        "SERVICE=WMS&VERSION=1.1.1&REQUEST=GetMap&LAYERS=parcels&STYLES=&SRS=EPSG:3857"
        + "&BBOX=3200000,4800000,3201000,4800500&WIDTH=400&HEIGHT=200&FORMAT=image/png";

    public static ServerSettings Server(
        string title = "City maps",
        string? publicUrl = null,
        ImmutableArray<IPNetwork> trusted = default
    ) =>
        new(
            title,
            publicUrl is null ? null : new Uri(publicUrl),
            trusted.IsDefault ? [] : trusted,
            [],
            [],
            null,
            new LimitSettings(TimeSpan.FromSeconds(10), 2_000_000, 128_000_000, 10_000, null)
        );

    public static Snapshot Snapshot(ServerSettings? server = null, params CompiledLayer[] layers)
    {
        if (layers.Length == 0)
        {
            var hidden = Layer("hidden", FakeProjection.Wgs84, null, "default");
            layers =
            [
                Layer(
                    "parcels",
                    FakeProjection.Mercator,
                    new Box(3200000, 4800000, 3300000, 5050000),
                    "default",
                    "outline"
                ),
                Layer("roads", FakeProjection.Wgs84, new Box(26, 36, 45, 42), "thin", "default"),
                Layer("stops", FakeProjection.Wgs84, new Box(26, 36, 45, 42), "first", "second"),
                hidden with
                {
                    Definition = hidden.Definition with { Services = LayerServices.Wfs },
                },
            ];
        }
        return new Snapshot(
            17,
            "digest",
            server ?? Server(),
            [FakeProjection.Mercator],
            [.. layers],
            layers.ToFrozenDictionary(layer => layer.Definition.Name, StringComparer.Ordinal)
        );
    }

    /// <summary>The same snapshot, publishing these CRSs. The boxes of the layers are made again for them.</summary>
    public static Snapshot WithCrs(Snapshot snapshot, params Crs[] published)
    {
        var layers = snapshot
            .InOrder.Select(layer => layer with { Extent = ExtentOf(layer.Facts, published) })
            .ToArray();
        return snapshot with
        {
            PublishedCrs = [.. published],
            InOrder = [.. layers],
            Layers = layers.ToFrozenDictionary(layer => layer.Definition.Name, StringComparer.Ordinal),
        };
    }

    /// <summary>
    /// What the compiler of the snapshot would write, for the few cases of these tests. The numbers of EPSG:5254
    /// are fixed, as in <see cref="FakeProjection"/>.
    /// </summary>
    public static LayerExtent ExtentOf(LayerFacts facts, params Crs[] published)
    {
        var stored = facts.Crs;
        var geographic =
            facts.Extent is not { } box ? new Box(-180, -85.0511287798066, 180, 85.0511287798066)
            : stored.Id == "EPSG:3857"
                ? new Box(
                    FakeProjection.Lon(box.MinX),
                    FakeProjection.Lat(box.MinY),
                    FakeProjection.Lon(box.MaxX),
                    FakeProjection.Lat(box.MaxY)
                )
            : box;
        var boxes = new List<PublishedBox>();
        foreach (var crs in published.Length == 0 ? [FakeProjection.Mercator] : published)
        {
            Box? found = crs.Id switch
            {
                _ when crs.Id == stored.Id && facts.Extent is { } own => own,
                "EPSG:3857" when facts.Extent is null => crs.AreaOfUse,
                "EPSG:3857" => Finite(
                    new Box(
                        FakeProjection.X(geographic.MinX),
                        FakeProjection.Y(geographic.MinY),
                        FakeProjection.X(geographic.MaxX),
                        FakeProjection.Y(geographic.MaxY)
                    )
                ),
                "EPSG:4326" => geographic,
                "EPSG:5254" => new Box(250_000, 4_000_000, 750_000, 4_600_000),
                _ => null,
            };
            if (found is { } value)
            {
                boxes.Add(new PublishedBox(crs, value));
            }
        }

        return new LayerExtent(geographic, [.. boxes]);

        static Box? Finite(Box box) =>
            double.IsFinite(box.MinX)
            && double.IsFinite(box.MinY)
            && double.IsFinite(box.MaxX)
            && double.IsFinite(box.MaxY)
                ? box
                : null;
    }

    public static CompiledLayer Layer(string name, Crs crs, Box? extent, params string[] styles)
    {
        var facts = new LayerFacts(crs, GeometryKind.Polygon, ["id"], true, 1, extent, null, [], []);
        return new CompiledLayer(
            new LayerDefinition(
                name,
                name,
                "",
                "city",
                name,
                null,
                null,
                [],
                null,
                null,
                LayerServices.Wms | LayerServices.Wfs,
                null,
                null,
                OverviewMode.Auto,
                null,
                new Dictionary<string, LayerRights> { [LayerDefinition.Public] = LayerRights.All }.ToFrozenDictionary()
            ),
            facts,
            "build",
            [],
            [.. styles.Select(style => Style(style, (0, double.PositiveInfinity)))],
            ExtentOf(facts)
        );
    }

    public static CompiledStyle Style(string name, params (double From, double To)[] ranges) =>
        new(name, 1, [.. ranges.Select(r => new CompiledRule(-1, r.From, r.To, new Rgba(1, 2, 3, 255), null, null))]);
}
