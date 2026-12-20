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

    /// <summary>
    /// The <c>when</c> of every rule of every style of this layer: styles in the order of the document, rules in their
    /// order, rules without <c>when</c> left out. A condition that several rules share is listed once for each rule.
    /// A source checks each one when it inspects the layer, as it checks <see cref="Filter"/>. They change no fact.
    /// <see cref="CompiledLayer.Conditions"/> holds the same conditions without repeats. Empty: no rule has a condition.
    /// </summary>
    /// <remarks>It repeats what the styles of the document say, so it adds nothing to the digest.</remarks>
    public ImmutableArray<StyleCondition> StyleConditions { get; init; } = [];
}

/// <summary>The condition of one rule of a style, and where that rule stands.</summary>
/// <param name="Style">The name of the style.</param>
/// <param name="Rule">The place of the rule in its style, from 0, as in <see cref="CompiledStyle.Rules"/>.</param>
/// <param name="Condition">The parsed <c>when</c>.</param>
public sealed record StyleCondition(string Style, int Rule, RowFilter Condition);

/// <summary>The mark of a route whose module asks <see cref="LayerDefinition.RightsOf"/> before it answers.</summary>
public sealed class AsksRights;
