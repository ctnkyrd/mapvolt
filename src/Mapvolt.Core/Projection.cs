using System.Collections.Immutable;

namespace Mapvolt.Core;

// ---- projection ----
public sealed record Crs(string Id, bool NorthFirst, bool IsGeographic, double MetresPerUnit, Box AreaOfUse)
{
    /// <summary>
    /// The ways to other systems, chosen once when the snapshot is compiled. Only on LayerFacts.Crs of a compiled
    /// layer, empty on a published system.
    /// </summary>
    public ImmutableArray<CrsOperation> Operations { get; init; } = [];

    /// <summary>The operations follow from the system, the extent and the document, so equality leaves them out.</summary>
    public bool Equals(Crs? other) =>
        other is not null
        && Id == other.Id
        && NorthFirst == other.NorthFirst
        && IsGeographic == other.IsGeographic
        && MetresPerUnit.Equals(other.MetresPerUnit)
        && AreaOfUse == other.AreaOfUse;

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Id);
}

/// <summary>Definition is text that only the projection reads. Accuracy in metres; null: not stated.</summary>
public sealed record CrsOperation(
    string To,
    string Definition,
    string Name,
    string? Code,
    double? Accuracy,
    bool IsBallpark,
    bool CoversLayer,
    ImmutableArray<string> MissingGrids
);

public sealed record MapView(Crs Crs, Box Box, PixelSize Size);

/// <summary>
/// ToPixels, Transform and TransformBounds use the operation of the side that has one, in both directions. A pair
/// that needs one and has none is a bug and throws.
/// </summary>
public interface IProjection
{
    Crs Resolve(string id); // throws for unknown ids

    /// <summary>
    /// The table's system with the operations it needs: the one to EPSG:4326, which also serves EPSG:3857 and CRS:84,
    /// and one for each other system of <paramref name="others"/>. It replaces operations that were there. The same
    /// input gives the same answer. Safe from several threads. Only while a snapshot is compiled, never in a request.
    /// UnknownCrs: no usable operation is left; the text names both systems.
    /// </summary>
    Crs Connect(Crs table, Box? extent, ImmutableArray<Crs> others);

    /// <summary>
    /// Table units to pixels, through the 17 x 17 grid. Measures, then thins. Maps: 0.25 px.
    /// Overview builder: 0, and the "picture" is a region of cells.
    /// Positions are rounded to 1/256 px after the move to the corner of the picture, so a picture and its tiles
    /// get the same numbers.
    /// </summary>
    PixelBatch ToPixels(
        ICpuSlot slot,
        GeometryBatch batch,
        Crs from,
        MapView view,
        float thinning,
        IMemoryLease memory
    );

    /// <summary>Exact, in place. Returns the first vertex that failed, or -1.</summary>
    int Transform(ICpuSlot slot, Crs from, Crs to, Span<double> xy);

    /// <summary>Never smaller than the true box. Null: nothing of the box has a place.</summary>
    Box? TransformBounds(ICpuSlot slot, Crs from, Crs to, Box box);
}
