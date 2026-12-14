using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>
/// The memory that Skia takes to fill a polygon, which lies outside our pool (step 6 of section 8 of the
/// specification). Lines go to Skia in parts and stay small; a filled polygon cannot be divided.
/// </summary>
internal static class FillMemory
{
    /// <summary>[estimate] Up to here it is too little to be counted: 9 MB.</summary>
    public const int FreePoints = 100_000;

    /// <summary>[measured] 65 to 90 bytes.</summary>
    public const long BytesPerPoint = 90;

    /// <summary>
    /// Bytes to book for a piece: those of its largest polygon, because one is drawn after the other. All points of
    /// the feature count, over all its parts and rings, as they are left after thinning: Skia gets them as one shape.
    /// </summary>
    public static long Of(ReadOnlySpan<DrawItem> piece, IReadOnlyList<PixelBatch> batches, CompiledStyle style)
    {
        var largest = 0;
        foreach (ref readonly var item in piece)
        {
            var batch = batches[item.Batch];
            if (batch.Kinds[item.Feature] == GeometryKind.Polygon && style.Rules[item.Rule].Fill is not null)
            {
                var parts = batch.FirstPart;
                var rings = batch.FirstRing;
                var vertices = batch.FirstVertex;
                var points = vertices[rings[parts[item.Feature + 1]]] - vertices[rings[parts[item.Feature]]];
                largest = Math.Max(largest, points);
            }
        }
        return largest > FreePoints ? largest * BytesPerPoint : 0;
    }
}
