using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Net;

namespace Mapvolt.Core;

// document, checked but not yet connected to a database (keys of section 1.2)
public sealed record LimitSettings(
    TimeSpan Deadline,
    int LiveRows,
    long WaitingBytes,
    int PageFeatures,
    int? PictureSide
);

public sealed record ServerSettings(
    string Title,
    Uri? PublicUrl,
    ImmutableArray<IPNetwork> TrustedProxies,
    ImmutableArray<string> Cors,
    ImmutableArray<string> Crs,
    string? FeatureNamespace,
    LimitSettings Limits
);

/// <summary>A source of the document. <c>Connection</c> holds the reference (<c>env:CITY_DB</c>), never the resolved text.</summary>
public sealed record SourceDefinition(string Name, string Connection, GeometryEncoding Transfer, double RandomPageCost);

[Flags]
public enum LayerServices
{
    None = 0,
    Wms = 1,
    Wfs = 2,
}

public enum OverviewMode
{
    Auto,
    Off,
    Fixed,
}

/// <summary>What a client may do with a layer: look at it on a map, take its features, or both.</summary>
[Flags]
public enum LayerRights : byte
{
    None = 0,
    Map = 1,
    Features = 2,
    All = 3,
}

public sealed record LayerDefinition(
    string Name,
    string Title,
    string Abstract,
    string Source,
    string Table,
    string? Geometry,
    int? Srid,
    ImmutableArray<string> Key,
    RowFilter? Filter,
    Box? Extent,
    LayerServices Services,
    ImmutableArray<string>? Properties,
    TimeSpan? Refresh,
    OverviewMode Overview,
    int? FinestLevel,
    FrozenDictionary<string, LayerRights> Access // client or Public, by ordinal name; last and required, so no code forgets it
)
{
    /// <summary>The name in <see cref="Access"/> of what everybody has, with a key or without.</summary>
    public const string Public = "public";

    /// <summary>
    /// What everybody has, plus what this client has, so a client never has less than somebody without a key. No
    /// entries: nobody. Ask for one right with <c>HasFlag</c>: a client with <see cref="LayerRights.Map"/> alone may
    /// not take features. An unknown client has what everybody has: whether it exists is asked elsewhere.
    /// </summary>
    public LayerRights RightsOf(string? client) =>
        Access.GetValueOrDefault(Public) | (client is null ? LayerRights.None : Access.GetValueOrDefault(client));
}

/// <summary>The mark of a route whose module asks <see cref="LayerDefinition.RightsOf"/> before it answers.</summary>
public sealed class AsksRights;
