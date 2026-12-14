using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>
/// What WFS shows of a layer. <see cref="Layer"/> is null while it cannot be read. <see cref="CrsId"/> is the system of
/// the table, or for such a layer the best guess (see <see cref="FeatureTypes.Visible"/>). <see cref="Geographic"/> has
/// longitude first; null means that nobody knows it. Only <see cref="FeatureTypes"/> makes one.
/// </summary>
internal sealed record FeatureType(LayerDefinition Definition, CompiledLayer? Layer, string CrsId, Box? Geographic)
{
    public bool IsAvailable => Layer is not null;

    /// <summary>The published columns in the order of the schema, without the geometry. Empty if the layer is away.</summary>
    public ImmutableArray<AttributeColumn> Columns => throw new NotImplementedException();

    /// <summary>The name of the geometry column in the table. It is always the last element.</summary>
    public string? Geometry => throw new NotImplementedException();

    /// <summary>The only way from a name of a client to a column. Null: there is no such property, whatever the reason.</summary>
    public Property? Find(string name) => throw new NotImplementedException();
}

/// <summary>The name is that of the table. Type null: the geometry.</summary>
internal readonly record struct Property(string Name, AttributeType? Type);

/// <summary>
/// The only way from a name to a layer and the only list of layers that WFS offers. Every operation uses these two,
/// so that a later check of rights has one place to change. A layer that is not offered and one that does not exist
/// are the same: not found.
/// </summary>
internal static class FeatureTypes
{
    /// <summary>The prefix of every type name. Clients keep it in their projects, so it never changes.</summary>
    public const string Prefix = "mapvolt";

    /// <summary>The namespace if the document names none. Clients keep it too, so it never changes.</summary>
    public const string DefaultNamespace = "urn:mapvolt:features";

    private const string Wgs84 = "EPSG:4326";
    private const string Mercator = "EPSG:3857";

    public static string NamespaceOf(ServerSettings server) =>
        string.IsNullOrWhiteSpace(server.FeatureNamespace) ? DefaultNamespace : server.FeatureNamespace;

    public static string QualifiedName(FeatureType type) => $"{Prefix}:{type.Definition.Name}";

    /// <summary>Takes <c>mapvolt:parcels</c> and <c>parcels</c>. Null: there is no such layer for WFS.</summary>
    public static FeatureType? Find(Snapshot snapshot, string name)
    {
        var bare = name.StartsWith($"{Prefix}:", StringComparison.Ordinal) ? name[(Prefix.Length + 1)..] : name;
        if (snapshot.Layers.TryGetValue(bare, out var layer))
        {
            return Offer(layer);
        }
        var unavailable = snapshot.Unavailable.FirstOrDefault(other => other.Definition.Name == bare);
        return unavailable is null ? null : Offer(unavailable, snapshot.Server);
    }

    /// <summary>
    /// The layers for WFS in the order of the document, also those that cannot be read now: a client keeps the
    /// document longer than an outage lasts.
    /// </summary>
    public static ImmutableArray<FeatureType> Visible(Snapshot snapshot)
    {
        // The place of an unavailable layer counts all layers of the document, also those that WFS never shows.
        var all = snapshot.InOrder.Select(Offer).ToList();
        foreach (var layer in snapshot.Unavailable)
        {
            all.Insert(Math.Min(layer.Index, all.Count), Offer(layer, snapshot.Server));
        }
        return [.. all.OfType<FeatureType>()];
    }

    /// <summary>The one place that decides whether WFS offers a layer. Null: it does not.</summary>
    private static FeatureType? Offer(CompiledLayer layer) =>
        IsWfs(layer.Definition) && !layer.Facts.Key.IsDefaultOrEmpty
            ? new(
                layer.Definition,
                layer,
                layer.Facts.Crs.Id,
                layer.Facts.Extent is null ? null : layer.Extent.Geographic
            )
            : null;

    /// <summary>The same for a layer that cannot be read now. Nobody knows its key, so it stays in the list.</summary>
    private static FeatureType? Offer(UnavailableLayer layer, ServerSettings server) =>
        IsWfs(layer.Definition)
            ? new(layer.Definition, Layer: null, GuessCrs(layer.Definition, server), layer.Extent?.Geographic)
            : null;

    /// <summary>The system of the document if WFS offers it for every layer: the two defaults and server.crs.</summary>
    private static string GuessCrs(LayerDefinition layer, ServerSettings server)
    {
        var id = $"EPSG:{layer.Srid}";
        return layer.Srid is not null && (id is Wgs84 or Mercator || server.Crs.Contains(id)) ? id : Wgs84;
    }

    private static bool IsWfs(LayerDefinition layer) => layer.Services.HasFlag(LayerServices.Wfs);
}
