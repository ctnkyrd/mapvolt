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
    FrozenDictionary<string, LayerRights> Access
)
{
    public const string Public = "public";

    // Stub of the acceptance tests of part A1: not written yet.
    public LayerRights RightsOf(string? client) => LayerRights.None;
}
