using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Xml;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Http;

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
    public ImmutableArray<AttributeColumn> Columns { get; } = Published(Layer);

    /// <summary>The name of the geometry column in the table. It is always the last element.</summary>
    public string? Geometry => Layer?.Facts.GeometryColumn;

    /// <summary>The only way from a name of a client to a column. Null: there is no such property, whatever the reason.</summary>
    public Property? Find(string name)
    {
        var bare = FeatureTypes.WithoutPrefix(name);
        return FindWritten(bare) ?? (bare == name ? null : FindWritten(name));
    }

    /// <summary>First the name as in the schema, then as in the table.</summary>
    private Property? FindWritten(string name) => FindColumn(XmlConvert.DecodeName(name)) ?? FindColumn(name);

    private Property? FindColumn(string name)
    {
        foreach (var column in Columns)
        {
            if (column.Name == name)
            {
                return new(column.Name, column.Type);
            }
        }
        return name == Geometry ? new(name, null) : null;
    }

    /// <summary>The list of the document, each column once, if the server can read it; without a list all columns.</summary>
    private static ImmutableArray<AttributeColumn> Published(CompiledLayer? layer)
    {
        if (layer is null)
        {
            return [];
        }
        if (layer.Definition.Properties is not { } names)
        {
            return layer.Facts.Columns;
        }
        var columns = layer.Facts.Columns.ToDictionary(column => column.Name, StringComparer.Ordinal);
        return [.. names.Distinct(StringComparer.Ordinal).Where(columns.ContainsKey).Select(name => columns[name])];
    }
}

/// <summary>The name is that of the table. Type null: the geometry.</summary>
internal readonly record struct Property(string Name, AttributeType? Type);

/// <summary>
/// The only way from a name to a layer and the only list of layers that WFS offers. Every operation uses these, and
/// they ask for the right of the client. A layer that is not offered, one that the client may not take and one that
/// does not exist are the same: not found.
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
    /// <param name="client">A client of the snapshot. Null: nobody, who gets only what is public.</param>
    /// <remarks>Makes the names of away layers each time. Requests use the other form, with those of the snapshot.</remarks>
    public static FeatureType? Find(Snapshot snapshot, string name, string? client = null) =>
        Find(AwayByName(snapshot), snapshot, name, client);

    /// <summary>
    /// As above, with <see cref="AwayByName"/> of this snapshot. Two lookups by name for every name, so the time of an
    /// answer does not tell whether a hidden layer exists, however many layers are away.
    /// </summary>
    public static FeatureType? Find(
        FrozenDictionary<string, UnavailableLayer> away,
        Snapshot snapshot,
        string name,
        string? client = null
    )
    {
        var bare = WithoutPrefix(name);
        if (snapshot.Layers.TryGetValue(bare, out var layer))
        {
            return IsSeenBy(layer.Definition, client) ? Offer(layer) : null;
        }
        return away.TryGetValue(bare, out var unavailable) && IsSeenBy(unavailable.Definition, client)
            ? Offer(unavailable, snapshot.Server)
            : null;
    }

    /// <summary>The layers that are away, by name, with the case rule of <see cref="Snapshot.Layers"/>. The first wins.</summary>
    public static FrozenDictionary<string, UnavailableLayer> AwayByName(Snapshot snapshot)
    {
        var away = new Dictionary<string, UnavailableLayer>(snapshot.Layers.Comparer);
        foreach (var layer in snapshot.Unavailable)
        {
            away.TryAdd(layer.Definition.Name, layer);
        }
        return away.ToFrozenDictionary(snapshot.Layers.Comparer);
    }

    /// <summary>The one rule of rights: WFS offers the layer, and the client may take its features.</summary>
    /// <param name="client">Null: nobody, who sees what is public.</param>
    public static bool IsSeenBy(LayerDefinition layer, string? client) =>
        IsWfs(layer) && layer.RightsOf(client).HasFlag(LayerRights.Features);

    /// <summary>From the definitions, so an outage does not make a public service ask for keys.</summary>
    public static bool HasPublicType(Snapshot snapshot) =>
        snapshot.InOrder.Any(layer => IsSeenBy(layer.Definition, null))
        || snapshot.Unavailable.Any(layer => IsSeenBy(layer.Definition, null));

    /// <summary>The value of TYPENAMES: the types in its order, each once.</summary>
    /// <param name="find">Finds one name as <see cref="Find"/> does.</param>
    /// <param name="asksForKey">
    /// Nobody asks, and the snapshot has clients: a name that is not found may need a key, so the answer says so,
    /// whether the layer exists or not.
    /// </param>
    public static ImmutableArray<FeatureType> Read(
        string names,
        Func<string, FeatureType?> find,
        bool asksForKey = false
    )
    {
        var types = ImmutableArray.CreateBuilder<FeatureType>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names.Split(','))
        {
            // Before the lookup, so a long list of one name costs one lookup.
            if (!seen.Add(WithoutPrefix(name)))
            {
                continue;
            }
            types.Add(find(name) ?? throw (asksForKey ? NotPublic(name) : Unknown(name)));
        }
        return types.DrainToImmutable();
    }

    private static WfsException Unknown(string name) =>
        new(
            WfsException.InvalidParameterValue,
            "typenames",
            $"TYPENAMES contains {RequestText.Quote(name)}, which is not a layer of this service. "
                + "Use the names listed by GetCapabilities; upper and lower case matter."
        );

    /// <summary>OGC 06-121r3 requires a code; NoApplicableCode is the only one that gives no wrong hint.</summary>
    private static WfsException NotPublic(string name) =>
        new(
            WfsException.NoApplicableCode,
            null,
            $"TYPENAMES contains {RequestText.Quote(name)}, which is not a public layer of this service. Send an "
                + "access key as the password of HTTP Basic or as a Bearer token, or use the names listed by "
                + "GetCapabilities; upper and lower case matter."
        )
        {
            Status = StatusCodes.Status401Unauthorized,
        };

    /// <summary>Cuts <c>mapvolt:</c> once.</summary>
    public static string WithoutPrefix(string name) =>
        name.StartsWith($"{Prefix}:", StringComparison.Ordinal) ? name[(Prefix.Length + 1)..] : name;

    /// <summary>
    /// The layers for WFS that the client may take, in the order of the document, also those that cannot be read now:
    /// a client keeps the document longer than an outage lasts.
    /// </summary>
    /// <param name="client">Null: nobody, who sees what is public.</param>
    public static ImmutableArray<FeatureType> Visible(Snapshot snapshot, string? client = null) =>
        [.. Offered(snapshot).Where(type => IsSeenBy(type.Definition, client))];

    /// <summary>All layers for WFS, whoever may take them. Only for documents that are shared and cut per client.</summary>
    public static ImmutableArray<FeatureType> Offered(Snapshot snapshot)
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
