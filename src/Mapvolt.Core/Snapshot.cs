using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Mapvolt.Core;

// ---- snapshot: plain managed data, no native handles, so requests need no lease on it ----
public sealed record Snapshot(
    long Revision,
    string Digest,
    ServerSettings Server,
    ImmutableArray<Crs> PublishedCrs, // what Capabilities offer, first entry is the default
    ImmutableArray<CompiledLayer> InOrder, // the layers that can be drawn, in the order of the document
    FrozenDictionary<string, CompiledLayer> Layers // the same layers by name
)
{
    /// <summary>
    /// The other layers of the document, in its order: offered, but not drawn until their tables can be checked. They
    /// are in neither list above, so code that draws never meets a layer without facts.
    /// </summary>
    public ImmutableArray<UnavailableLayer> Unavailable { get; init; } = [];

    /// <summary>
    /// The names of the clients in the document. Empty: no key is ever needed, because every layer is public. Never a
    /// reason to skip <see cref="LayerDefinition.RightsOf"/>.
    /// </summary>
    public FrozenSet<string> Clients { get; init; } = [];
}

/// <summary>
/// The table does not fit the layer any more, or the source does not answer and nothing is known about the table.
/// A request for the layer ends with <see cref="ErrorKind.SourceUnavailable"/>.
/// </summary>
public sealed record UnavailableLayer(
    int Index, // place among all layers of the document, so that Capabilities keep its order
    LayerDefinition Definition,
    ImmutableArray<CompiledStyle> Styles, // for names and scale ranges; Condition points to nothing here
    LayerExtent? Extent, // null: not known
    string Reason // may be shown to a client
);

// CompiledLayer additionally holds the distinct conditions; CompiledRule.Condition is an index into them
public sealed record CompiledLayer(
    LayerDefinition Definition,
    LayerFacts Facts,
    string BuildDigest,
    ImmutableArray<RowFilter> Conditions, // distinct; CompiledRule.Condition is an index into them
    ImmutableArray<CompiledStyle> Styles,
    LayerExtent Extent
);

/// <summary>Computed once, when the snapshot is compiled. East first, cut to the area of use.</summary>
public sealed record LayerExtent(Box Geographic, ImmutableArray<PublishedBox> Published);

/// <summary>No entry for a CRS: the area of use does not touch the layer.</summary>
public readonly record struct PublishedBox(Crs Crs, Box Box);

public sealed record LayerFacts(
    Crs Crs,
    GeometryKind? OnlyKind,
    ImmutableArray<string> Key,
    bool KeyIsUnique,
    long EstimatedRows,
    Box? Extent,
    bool? PolygonsOverlap, // from the builder; null is treated as true
    ImmutableArray<AttributeColumn> Columns,
    ImmutableArray<string> Warnings,
    string? GeometryColumn = null, // the name in the table
    bool Multi = true // false: the column allows only single geometries
);

public readonly record struct DataFingerprint(uint Oid, uint FileNode, long Inserted, long Updated, long Deleted);

// who finds the source of a layer, and the active snapshot
public interface IVectorSources
{
    IVectorSource Get(string name);
}

public interface ISnapshotProvider
{
    Snapshot? Current { get; } // null: nothing loaded yet
}
