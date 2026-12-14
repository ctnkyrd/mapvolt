using System.Collections.Frozen;
using System.Xml.Linq;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wms.Tests.Samples;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>Five layers that can all be drawn, and the same document during an outage of some of them.</summary>
internal static class UnavailableLayerSamples
{
    // The two sentences of the contract. The compiler of the snapshot writes them.
    public const string Silent = "Source city cannot be read at the moment.";
    public const string DoesNotFit = "It does not fit its table any more; the operator has to check it.";

    public static readonly string[] Versions = ["1.3.0", "1.1.1"];

    private static readonly (double, double) _always = (0, double.PositiveInfinity);

    /// <summary>
    /// Lakes reach farthest to the west and south, roads to the east and north. Ponds are one point and have odd texts.
    /// Offices are for WFS only and cover nearly the whole world.
    /// </summary>
    public static Snapshot Full()
    {
        var ponds = Layer("ponds", new(44, 40, 44, 40), Style("first", (500, 10000)), Style("second", (1000, 70000.5)));
        var texts = ponds.Definition with { Title = "Göller <küçük> & İğdır", Abstract = "Satır \u0001" };
        var offices = Layer("offices", new(-170, -80, 170, 80), Style("default", _always));
        var wfs = offices.Definition with { Services = LayerServices.Wfs };
        CompiledLayer[] layers =
        [
            Layer("lakes", new(26, 36, 30, 38), Style("default", (0, 25000)), Style("depth", (0, 50000))),
            Layer("parcels", new(28, 39, 29, 40), Style("default", _always), Style("outline", _always)),
            Define(ponds, texts),
            Define(offices, wfs),
            Layer("roads", new(27, 37, 45, 41), Style("thin", _always)),
        ];
        return WithCrs(Snapshot(null, layers), FakeProjection.Mercator, FakeProjection.Tm30, FakeProjection.Wgs84);
    }

    private static CompiledLayer Define(CompiledLayer layer, LayerDefinition definition) =>
        new(definition, layer.Facts, "build", [], layer.Styles, layer.Extent);

    private static CompiledLayer Layer(string name, Box extent, params CompiledStyle[] styles) =>
        Samples.Layer(name, FakeProjection.Wgs84, extent) with
        {
            Styles = [.. styles],
        };

    /// <summary>The same document and revision while these layers cannot be drawn.</summary>
    public static Snapshot Without(this Snapshot full, string[] names, bool extentKnown = true, string? reason = null)
    {
        UnavailableLayer Off(CompiledLayer layer, int index)
        {
            var text = reason ?? (layer.Definition.Name == "ponds" ? DoesNotFit : Silent);
            return new(index, layer.Definition, layer.Styles, extentKnown ? layer.Extent : null, text);
        }
        var left = full.InOrder.Where(layer => !names.Contains(layer.Definition.Name)).ToArray();
        return full with
        {
            InOrder = [.. left],
            Layers = left.ToFrozenDictionary(layer => layer.Definition.Name, StringComparer.Ordinal),
            Unavailable = [.. full.InOrder.Select(Off).Where(layer => names.Contains(layer.Definition.Name))],
        };
    }

    public static string Capabilities(string version) => $"REQUEST=GetCapabilities&VERSION={version}";

    public static Task<XDocument> ReadCapabilitiesAsync(this TestServer server, Snapshot snapshot, string version)
    {
        server.Snapshots.Current = snapshot;
        var type = version == "1.3.0" ? "text/xml" : "application/vnd.ogc.wms_xml";
        return server.GetCapabilitiesAsync(Capabilities(version), type);
    }

    /// <summary>A GetMap at about 1:8,929. A change replaces the parameter of its name; {CRS} is CRS or SRS.</summary>
    public static string Map(string version, string layers, string styles = "", string change = "")
    {
        var (query, crs) = version == "1.3.0" ? (Map130, "CRS") : (Map111, "SRS");
        foreach (var part in new[] { $"LAYERS={layers}", $"STYLES={styles}", change.Replace("{CRS}", crs) })
        {
            var name = part.Split('=')[0] + "=";
            query = string.Join('&', query.Split('&').Where(old => !old.StartsWith(name)).Append(part));
        }
        return query;
    }
}
