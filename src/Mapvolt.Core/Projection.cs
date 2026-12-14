namespace Mapvolt.Core;

// ---- projection ----
public sealed record Crs(string Id, bool NorthFirst, bool IsGeographic, double MetresPerUnit, Box AreaOfUse);

public sealed record MapView(Crs Crs, Box Box, PixelSize Size);

public interface IProjection
{
    Crs Resolve(string id); // throws for unknown ids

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

    Box? TransformBounds(ICpuSlot slot, Crs from, Crs to, Box box);
}
