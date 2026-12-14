using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>
/// An estimate of the work to draw one feature, in pixels that are filled. It only decides how many features go into
/// one piece, so it decides how soon a map can hand over its slot to others that wait, and never changes the picture.
/// </summary>
internal readonly struct DrawingCost(PixelSize size, double reach)
{
    /// <summary>[estimate] A piece ends when it has reached this much: some 50 ms.</summary>
    public const double OfPiece = 64_000_000;

    private readonly double _symbol = Math.Min((double)size.Width * size.Height, 4 * (reach + 1) * (reach + 1));

    /// <summary>[estimate] A point of a line costs as much as this many filled pixels.</summary>
    private const double OfPoint = 600;

    public double Largest(PixelBatch batch) => Of(batch, 0, batch.Kinds.Length);

    /// <summary>The cost of the largest feature from <paramref name="first"/> to before <paramref name="end"/>.</summary>
    public double Of(PixelBatch batch, int first, int end)
    {
        var kinds = batch.Kinds;
        var parts = batch.FirstPart;
        var rings = batch.FirstRing;
        var vertices = batch.FirstVertex;
        var measures = batch.Measures;
        var largest = 0.0;
        for (var feature = first; feature < end; feature++)
        {
            double points = vertices[rings[parts[feature + 1]]] - vertices[rings[parts[feature]]];
            var cost = kinds[feature] is GeometryKind.Line or GeometryKind.Polygon
                ? points * OfPoint + Ink(measures[feature])
                : points * (OfPoint + _symbol);
            largest = Math.Max(largest, cost);
        }
        return largest;
    }

    private double Ink(in ShapeMeasure box)
    {
        var width = Math.Min(size.Width, box.MaxX + reach) - Math.Max(0, box.MinX - reach);
        var height = Math.Min(size.Height, box.MaxY + reach) - Math.Max(0, box.MinY - reach);
        var inSight = width > 0 && height > 0 ? width * height : 0;
        // A long thin line fills much less than its box. Both may be infinite or not a number far from the picture.
        var ink = box.Area + 2 * (reach + 1) * (box.Length + 2 * reach);
        return ink < inSight ? ink : inSight;
    }
}
