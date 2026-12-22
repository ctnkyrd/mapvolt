using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Projection;

/// <summary>
/// The first projection: EPSG:3857, EPSG:4326 and CRS:84, all by formula and without PROJ.
/// Every coordinate is east first. <see cref="Crs.NorthFirst"/> only tells the protocols how a request or an
/// answer orders its numbers.
/// </summary>
public sealed class ClosedFormProjection : IProjection
{
    // Half the side of the square world map: 180 degrees on the equator. Its upper edge lies at 85.0511 degrees.
    private const double HalfWorld = 20037508.342789244;

    private static readonly double _squareLatitude = Mercator.Latitude(HalfWorld);

    private enum Operation
    {
        None,
        ToMercator,
        FromMercator,
    }

    private static readonly Crs _webMercator = new(
        "EPSG:3857",
        NorthFirst: false,
        IsGeographic: false,
        MetresPerUnit: 1.0,
        new Box(-HalfWorld, -HalfWorld, HalfWorld, HalfWorld) // in metres: an area of use has the units of its system
    );

    private static readonly Crs _wgs84 = new(
        "EPSG:4326",
        NorthFirst: true,
        IsGeographic: true,
        Mercator.MetresPerDegree,
        new Box(-180, -90, 180, 90)
    );

    private static readonly Crs _crs84 = _wgs84 with { Id = "CRS:84", NorthFirst = false };

    public Crs Resolve(string id) =>
        id switch
        {
            "EPSG:3857" => _webMercator,
            "EPSG:4326" => _wgs84,
            "CRS:84" => _crs84,
            _ => throw Unknown(id),
        };

    /// <summary>The formulas serve every pair of the three systems, so the table needs no operation.</summary>
    public Crs Connect(Crs table, Box? extent, ImmutableArray<Crs> others)
    {
        RequireWay(table, _wgs84);
        foreach (var other in others)
        {
            RequireWay(table, other);
        }

        return table with
        {
            Operations = [],
        };
    }

    public PixelBatch ToPixels(
        ICpuSlot slot,
        GeometryBatch batch,
        Crs from,
        MapView view,
        float thinning,
        IMemoryLease memory
    ) =>
        PixelWriter.Write(
            batch,
            Find(from, view.Crs) switch
            {
                Operation.ToMercator => PointFormula.ToMercator,
                Operation.FromMercator => PointFormula.FromMercator,
                _ => PointFormula.Linear,
            },
            view,
            thinning,
            memory
        );

    /// <summary>A vertex that fails becomes positive infinity in both numbers, as in PROJ. The others are still transformed.</summary>
    public int Transform(ICpuSlot slot, Crs from, Crs to, Span<double> xy)
    {
        var operation = Find(from, to);
        var failed = -1;
        for (var i = 0; i + 1 < xy.Length; i += 2)
        {
            var (x, y) = Apply(operation, xy[i], xy[i + 1]);
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                x = y = double.PositiveInfinity;
                failed = failed < 0 ? i / 2 : failed;
            }

            xy[i] = x;
            xy[i + 1] = y;
        }

        return failed;
    }

    /// <summary>
    /// Both axes are transformed on their own and grow steadily, so the corners give the exact box. A box that
    /// reaches a pole or beyond cannot be shown in EPSG:3857 and is cut to its area of use first.
    /// Null: nothing is left of the box.
    /// </summary>
    public Box? TransformBounds(ICpuSlot slot, Crs from, Crs to, Box box)
    {
        var operation = Find(from, to);
        if (!(box.MinX <= box.MaxX && box.MinY <= box.MaxY))
        {
            return null;
        }

        if (operation == Operation.ToMercator && !(box.MinY > -90 && box.MaxY < 90))
        {
            box = box with { MinY = Math.Max(box.MinY, -_squareLatitude), MaxY = Math.Min(box.MaxY, _squareLatitude) };
            if (box.MinY > box.MaxY)
            {
                return null;
            }
        }

        var (minX, minY) = Apply(operation, box.MinX, box.MinY);
        var (maxX, maxY) = Apply(operation, box.MaxX, box.MaxY);
        return double.IsFinite(minX) && double.IsFinite(minY) && double.IsFinite(maxX) && double.IsFinite(maxY)
            ? new Box(minX, minY, maxX, maxY)
            : null;
    }

    private static (double X, double Y) Apply(Operation operation, double x, double y) =>
        operation switch
        {
            Operation.ToMercator => (Mercator.X(x), Mercator.Y(y)),
            Operation.FromMercator => (Mercator.Longitude(x), Mercator.Latitude(y)),
            _ => (x, y),
        };

    private static Operation Find(Crs from, Crs to) =>
        (IsMercator(from), IsMercator(to)) switch
        {
            (false, true) => Operation.ToMercator,
            (true, false) => Operation.FromMercator,
            _ => Operation.None,
        };

    private static bool IsMercator(Crs crs) =>
        crs.Id switch
        {
            "EPSG:3857" => true,
            "EPSG:4326" or "CRS:84" => false,
            _ => throw Unknown(crs.Id),
        };

    private static void RequireWay(Crs from, Crs to)
    {
        if (!IsKnown(from) || !IsKnown(to))
        {
            throw new MapvoltException(
                ErrorKind.UnknownCrs,
                $"There is no way from the coordinate system '{Shown(from.Id)}' to '{Shown(to.Id)}'. "
                    + "Use EPSG:3857, EPSG:4326 or CRS:84."
            );
        }
    }

    private static bool IsKnown(Crs crs) => crs.Id is "EPSG:3857" or "EPSG:4326" or "CRS:84";

    private static string Shown(string id) => id.Length <= 40 ? id : string.Concat(id.AsSpan(0, 40), "...");

    private static MapvoltException Unknown(string id) =>
        new(
            ErrorKind.UnknownCrs,
            $"The coordinate system '{Shown(id)}' is not available. Use EPSG:3857, EPSG:4326 or CRS:84."
        );
}
