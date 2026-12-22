using Mapvolt.Core;

namespace Mapvolt.Projection;

/// <summary>
/// Table units to pixels in one pass: formula, scale, measure, thin, move to the corner of the picture.
/// Thinning works on distances in pixels before the move, so a picture and the tiles of the same area keep
/// the same points. Positions are rounded to <see cref="Steps"/> parts of a pixel, so they also get the same
/// numbers: without it the last bit differs, and Skia, which draws on a grid of its own, can turn that bit into a
/// visible step.
/// </summary>
/// <remarks>
/// The numbers are the same when the corners are a whole number of pixels apart and the point is less than
/// 65,536 pixels away: up to there a float holds every step exactly. What remains is a point that lies between
/// two steps to within the error of a double: it may go to either side.
/// </remarks>
internal static class PixelWriter
{
    private const int SmallestRing = 4;

    /// <summary>A power of two, so that a step is exact in a float.</summary>
    private const double Steps = 256;

    /// <summary>
    /// How far rounding can move two points apart: half a step for each of them, in both directions at once.
    /// Thinning keeps this much below its limit, so that both together stay within it.
    /// </summary>
    private const double RoundingReserve = 1.4142135623730951 / Steps;

    public static PixelStore Write(
        GeometryBatch batch,
        PointFormula formula,
        MapView view,
        float thinning,
        IMemoryLease memory
    ) =>
        formula switch
        {
            PointFormula.ToMercator => Write<ToMercatorFormula>(batch, view, thinning, memory),
            PointFormula.FromMercator => Write<FromMercatorFormula>(batch, view, thinning, memory),
            _ => Write<LinearFormula>(batch, view, thinning, memory),
        };

    private static PixelStore Write<T>(GeometryBatch batch, MapView view, float thinning, IMemoryLease memory)
        where T : struct, IPointFormula
    {
        var kinds = batch.Kinds;
        var hasShapes = kinds.ContainsAnyExcept(GeometryKind.Point, GeometryKind.Empty);
        var store = new PixelStore(
            memory,
            new PixelStore.Capacity(
                batch.FeatureCount,
                batch.FirstRing.Length - 1,
                batch.FirstVertex.Length - 1,
                batch.Xy.Length / 2,
                hasShapes ? batch.FeatureCount : 0
            )
        );
        try
        {
            var tolerance = Math.Max(0, thinning - RoundingReserve);
            var used = Fill<T>(batch, new Frame(view), tolerance * tolerance, store);
            return store.Finish(used, memory);
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    private static PixelStore.Capacity Fill<T>(GeometryBatch batch, Frame frame, double thinning2, PixelStore store)
        where T : struct, IPointFormula
    {
        var kinds = batch.Kinds;
        var firstPart = batch.FirstPart;
        var firstRing = batch.FirstRing;
        var firstVertex = batch.FirstVertex;
        var source = batch.Xy;

        var outKinds = store.WriteKinds;
        var outFirstPart = store.WriteFirstPart;
        var outFirstRing = store.WriteFirstRing;
        var outFirstVertex = store.WriteFirstVertex;
        var outXy = store.WriteXy;
        var measures = store.WriteMeasures;

        int parts = 0,
            rings = 0,
            vertices = 0;
        outFirstRing[0] = 0;
        outFirstVertex[0] = 0;
        for (var feature = 0; feature < kinds.Length; feature++)
        {
            outFirstPart[feature] = parts;
            var kind = kinds[feature];
            var (keepParts, keepRings, keepVertices) = (parts, rings, vertices);
            var measure = new Measure();
            var finite = true;
            for (var part = firstPart[feature]; finite && part < firstPart[feature + 1]; part++)
            {
                for (var ring = firstRing[part]; finite && ring < firstRing[part + 1]; ring++)
                {
                    var from = source[(firstVertex[ring] * 2)..(firstVertex[ring + 1] * 2)];
                    var target = outXy.Slice(vertices * 2, from.Length);
                    var before = measure.Area;
                    var kept = AddRing<T>(from, target, kind, frame, thinning2, ref measure);
                    if (ring > firstRing[part])
                    {
                        measure.Area = before - (measure.Area - before); // a hole
                    }

                    finite = kept >= 0;
                    vertices += Math.Max(kept, 0);
                    outFirstVertex[++rings] = vertices;
                }

                outFirstRing[++parts] = rings;
            }

            if (!finite)
            {
                // Somewhere beyond a pole or too large for a float. The feature stays in its place, without a shape.
                (parts, rings, vertices) = (keepParts, keepRings, keepVertices);
                kind = GeometryKind.Empty;
            }

            outKinds[feature] = kind;
            if (measures.Length > 0)
            {
                measures[feature] = kind is GeometryKind.Line or GeometryKind.Polygon
                    ? measure.ToShape(frame)
                    : default;
            }
        }

        outFirstPart[kinds.Length] = parts;
        return new PixelStore.Capacity(kinds.Length, parts, rings, vertices, measures.Length);
    }

    /// <summary>Returns the number of points kept, or -1 if a coordinate is not finite.</summary>
    private static int AddRing<T>(
        ReadOnlySpan<double> source,
        Span<float> target,
        GeometryKind kind,
        Frame frame,
        double thinning2,
        ref Measure measure
    )
        where T : struct, IPointFormula
    {
        var count = source.Length / 2;
        if (count == 0)
        {
            return 0;
        }

        // Points of a multipoint are never thinned: each carries a symbol.
        var limit = kind == GeometryKind.Point ? 0 : thinning2;
        var (firstX, firstY) = Scaled<T>(source, 0, frame);
        double keptX = firstX,
            keptY = firstY,
            lastX = firstX,
            lastY = firstY,
            area = 0,
            length = 0;
        measure.Include(firstX, firstY);
        var finite = Put(target, 0, firstX, firstY, frame);
        var kept = 1;
        var middle = 0; // index of the only kept point between the ends
        for (var i = 1; i < count; i++)
        {
            var (x, y) = Scaled<T>(source, i, frame);
            measure.Include(x, y);
            double stepX = x - lastX,
                stepY = y - lastY;
            length += Math.Sqrt((stepX * stepX) + (stepY * stepY));
            area += ((lastX - firstX) * (y - firstY)) - ((x - firstX) * (lastY - firstY));
            (lastX, lastY) = (x, y);

            double dx = x - keptX,
                dy = y - keptY;
            if ((dx * dx) + (dy * dy) < limit && i < count - 1)
            {
                continue;
            }

            finite &= Put(target, kept, x, y, frame);
            middle = kept == 1 ? i : middle;
            kept++;
            (keptX, keptY) = (x, y);
        }

        // A dropped point may be NaN without reaching Put, but the length and the box then are not finite.
        if (!finite || !double.IsFinite(length))
        {
            return -1;
        }

        measure.Length += length;
        if (kind == GeometryKind.Polygon)
        {
            measure.Area += Math.Abs(area) / 2;
            return kept < SmallestRing && count >= SmallestRing
                ? RestoreRing<T>(source, target, frame, kept == 3 ? middle : 0)
                : kept;
        }

        // A closed line smaller than the limit would end as two equal points, which draw nothing.
        double endX = lastX - firstX,
            endY = lastY - firstY;
        if (kind == GeometryKind.Line && kept == 2 && count > 2 && (endX * endX) + (endY * endY) < limit)
        {
            var far = Farthest<T>(source, frame, 0, 0);
            PutSource<T>(source, target, 1, far, frame);
            PutSource<T>(source, target, 2, count - 1, frame);
            return 3;
        }

        return kept;
    }

    /// <summary>
    /// Too few points are left for a ring. Keeps both ends and the point that was kept (or the farthest one),
    /// and adds the point that lies farthest from the line between them.
    /// </summary>
    private static int RestoreRing<T>(ReadOnlySpan<double> source, Span<float> target, Frame frame, int middle)
        where T : struct, IPointFormula
    {
        var a = middle > 0 ? middle : Farthest<T>(source, frame, 0, 0);
        var b = Farthest<T>(source, frame, a, a);
        PutSource<T>(source, target, 1, Math.Min(a, b), frame);
        PutSource<T>(source, target, 2, Math.Max(a, b), frame);
        PutSource<T>(source, target, 3, (source.Length / 2) - 1, frame);
        return SmallestRing;
    }

    /// <summary>
    /// The inner point farthest from the first point (<paramref name="through"/> is 0) or from the line through
    /// the first point and that one. Never <paramref name="not"/>.
    /// </summary>
    private static int Farthest<T>(ReadOnlySpan<double> source, Frame frame, int through, int not)
        where T : struct, IPointFormula
    {
        var (x0, y0) = Scaled<T>(source, 0, frame);
        var (lineX, lineY) = Scaled<T>(source, through, frame);
        (lineX, lineY) = (lineX - x0, lineY - y0);
        var best = -1.0;
        var found = 0;
        for (var i = 1; i < (source.Length / 2) - 1; i++)
        {
            var (x, y) = Scaled<T>(source, i, frame);
            (x, y) = (x - x0, y - y0);
            var distance = through == 0 ? (x * x) + (y * y) : Math.Abs((lineX * y) - (lineY * x));
            if (distance > best && i != not)
            {
                (best, found) = (distance, i);
            }
        }

        return found;
    }

    private static void PutSource<T>(ReadOnlySpan<double> source, Span<float> target, int index, int from, Frame frame)
        where T : struct, IPointFormula
    {
        var (x, y) = Scaled<T>(source, from, frame);
        Put(target, index, x, y, frame);
    }

    /// <summary>One vertex in pixels, before the move to the corner of the picture.</summary>
    private static (double X, double Y) Scaled<T>(ReadOnlySpan<double> source, int vertex, Frame frame)
        where T : struct, IPointFormula
    {
        var (x, y) = T.Apply(source[2 * vertex], source[(2 * vertex) + 1]);
        return (x * frame.ScaleX, y * frame.ScaleY);
    }

    private static bool Put(Span<float> target, int index, double x, double y, Frame frame)
    {
        var px = Round(x - frame.Left);
        var py = Round(y - frame.Top);
        target[2 * index] = px;
        target[(2 * index) + 1] = py;
        return float.IsFinite(px) && float.IsFinite(py);
    }

    private static float Round(double pixels) => (float)(Math.Round(pixels * Steps) / Steps);

    /// <summary>Map units times scale, minus the top left corner, gives pixels. The y scale is negative: y grows downwards.</summary>
    private readonly struct Frame(MapView view)
    {
        public readonly double ScaleX = view.Size.Width / (view.Box.MaxX - view.Box.MinX);
        public readonly double ScaleY = -view.Size.Height / (view.Box.MaxY - view.Box.MinY);

        public double Left { get; } = view.Box.MinX * (view.Size.Width / (view.Box.MaxX - view.Box.MinX));
        public double Top { get; } = view.Box.MaxY * (-view.Size.Height / (view.Box.MaxY - view.Box.MinY));
    }

    private struct Measure()
    {
        private double _minX = double.PositiveInfinity;
        private double _minY = double.PositiveInfinity;
        private double _maxX = double.NegativeInfinity;
        private double _maxY = double.NegativeInfinity;
        public double Area = 0;
        public double Length = 0;

        public void Include(double x, double y)
        {
            _minX = x < _minX ? x : _minX;
            _maxX = x > _maxX ? x : _maxX;
            _minY = y < _minY ? y : _minY;
            _maxY = y > _maxY ? y : _maxY;
        }

        /// <summary>The box is rounded like the points: a tiny shape is drawn from its box alone.</summary>
        public readonly ShapeMeasure ToShape(Frame frame) =>
            new(
                Round(_minX - frame.Left),
                Round(_minY - frame.Top),
                Round(_maxX - frame.Left),
                Round(_maxY - frame.Top),
                (float)Math.Max(Area, 0),
                (float)Length
            );
    }
}
