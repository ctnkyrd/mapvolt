using Mapvolt.Core;

namespace Mapvolt.Projection;

/// <summary>
/// The exact way of many points in one call. An object and not an <see cref="IPointFormula"/>, because a PROJ context
/// belongs to a slot and one call per point is slow.
/// </summary>
internal interface IExactPoints
{
    /// <summary>The system that the points come from.</summary>
    Crs Table { get; }

    /// <summary>
    /// Table units to map units: x0, y0, x1, y1 ... in place. Takes any number. A point without a place becomes positive
    /// infinity in both numbers. A longitude lies within half a turn of 0.
    /// </summary>
    void Apply(Span<double> xy);
}

/// <summary>
/// Map units of the points of one picture. The exact way is asked at 17 x 17 points over the table box of the picture;
/// between them the numbers are interpolated. A finer grid is taken where that is not good enough, and where 65 x 65
/// points are not, every point goes the exact way. Section 5 of the specification.
/// </summary>
internal sealed class PointGrid
{
    /// <summary>Pixels of the picture that a test point may be away from its place.</summary>
    private const double Tolerance = 0.05;

    /// <summary>The part of the box that is added on each side.</summary>
    private const double Margin = 0.02;

    private const int Coarsest = 17;
    private const int Finest = 65;

    /// <summary>The parts of a side between the nodes and test points of the finest grid. Every coarser one uses some of them.</summary>
    private const int Parts = 2 * (Finest - 1);

    private const int LongestCall = 128; // points

    private readonly double _west,
        _south,
        _wide,
        _high;

    private double[] _nodes = []; // x and y of each, row by row from the south

    private PointGrid(IExactPoints exact, Box table)
    {
        Exact = exact;
        double wide = table.MaxX - table.MinX,
            high = table.MaxY - table.MinY;
        _west = table.MinX - (Margin * wide);
        _south = table.MinY - (Margin * high);
        _wide = wide * (1 + (2 * Margin));
        _high = high * (1 + (2 * Margin));
    }

    public IExactPoints Exact { get; }

    /// <summary>Points along a side: 17, 33 or 65. 0: every point goes the exact way.</summary>
    public int Points { get; private set; }

    /// <summary>Map units of 360 degrees, 0 if the numbers of the map are not longitudes.</summary>
    public static double TurnOf(Crs map) =>
        map.Id == "EPSG:3857" ? 360 * Mercator.MetresPerDegree
        : map.IsGeographic ? 360
        : 0;

    /// <param name="table">The box of the picture in the units of the table.</param>
    public static PointGrid Build(IExactPoints exact, Box table, MapView view)
    {
        var grid = new PointGrid(exact, table);
        if (grid._wide > 0 && grid._high > 0 && double.IsFinite(grid._wide) && double.IsFinite(grid._high))
        {
            grid.Points = grid.Refine(view);
        }

        if (grid.Points == 0)
        {
            grid._nodes = [];
        }

        return grid;
    }

    /// <summary>
    /// Points from table units to map units, each on its own: a longitude is as the exact way gives it. No place:
    /// positive infinity in both numbers.
    /// </summary>
    public void Apply(ReadOnlySpan<double> ring, Span<double> target)
    {
        // Most rings are short, and a buffer on the stack is cleared each time.
        var most = Math.Min(LongestCall, ring.Length / 2);
        Span<double> asked = stackalloc double[2 * most];
        Span<int> places = stackalloc int[most];
        var count = 0;
        for (var i = 0; i < ring.Length; i += 2)
        {
            if (Points != 0 && TryInterpolate(ring[i], ring[i + 1], out target[i], out target[i + 1]))
            {
                continue;
            }

            (asked[2 * count], asked[(2 * count) + 1], places[count]) = (ring[i], ring[i + 1], i);
            if (++count == most)
            {
                Ask(asked, places, target);
                count = 0;
            }
        }

        if (count > 0)
        {
            Ask(asked[..(2 * count)], places[..count], target);
        }
    }

    private void Ask(Span<double> asked, ReadOnlySpan<int> places, Span<double> target)
    {
        Exact.Apply(asked);
        for (var i = 0; i < places.Length; i++)
        {
            asked.Slice(2 * i, 2).CopyTo(target[places[i]..]);
        }
    }

    /// <summary>False outside the grid, and for a number that is none.</summary>
    private bool TryInterpolate(double x, double y, out double mapX, out double mapY)
    {
        double column = (x - _west) / _wide * (Points - 1),
            row = (y - _south) / _high * (Points - 1);
        if (!(column >= 0 && row >= 0 && column < Points - 1 && row < Points - 1))
        {
            (mapX, mapY) = (0, 0);
            return false;
        }

        (mapX, mapY) = Between(Points, (int)column, (int)row, column - (int)column, row - (int)row);
        return true;
    }

    /// <summary>A place in the cell to the right of and above a node. <paramref name="u"/> and <paramref name="v"/> go from 0 to 1.</summary>
    private (double X, double Y) Between(int points, int left, int below, double u, double v)
    {
        var low = _nodes.AsSpan(2 * ((below * points) + left), 4);
        var high = _nodes.AsSpan(2 * (((below + 1) * points) + left), 4);
        double lowX = low[0] + ((low[2] - low[0]) * u),
            lowY = low[1] + ((low[3] - low[1]) * u),
            highX = high[0] + ((high[2] - high[0]) * u),
            highY = high[1] + ((high[3] - high[1]) * u);
        return (lowX + ((highX - lowX) * v), lowY + ((highY - lowY) * v));
    }

    /// <summary>The first grid that is good enough, whose nodes then stay, or 0.</summary>
    private int Refine(MapView view)
    {
        if (!TryFirstNodes(TurnOf(view.Crs)))
        {
            return 0;
        }

        // Each step divides the error by about four. Above these limits the finest grid is not good enough either.
        foreach (
            var (points, hopeless) in (ReadOnlySpan<(int, double)>)[(Coarsest, 0.8), (33, 0.2), (Finest, Tolerance)]
        )
        {
            // The nodes and the test points of a grid are the nodes of the next one.
            var side = (2 * points) - 1;
            var next = points < Finest ? new double[2 * side * side] : [];
            var error = Test(points, hopeless, view, next);
            if (error <= Tolerance)
            {
                return points;
            }

            if (error > hopeless)
            {
                return 0;
            }

            _nodes = next;
        }

        return 0;
    }

    /// <summary>False if a node has no place, or if the longitude jumps between neighbours: at 180 degrees or around a pole.</summary>
    private bool TryFirstNodes(double turn)
    {
        const int Step = Parts / (Coarsest - 1);
        _nodes = new double[2 * Coarsest * Coarsest];
        for (var i = 0; i < Coarsest * Coarsest; i++)
        {
            (_nodes[2 * i], _nodes[(2 * i) + 1]) = Place(i % Coarsest * Step, i / Coarsest * Step);
        }

        Exact.Apply(_nodes);
        for (var i = 0; i < Coarsest * Coarsest; i++)
        {
            var x = _nodes[2 * i];
            if (
                !double.IsFinite(x)
                || (i % Coarsest > 0 && Jumps(x - _nodes[2 * (i - 1)]))
                || (i >= Coarsest && Jumps(x - _nodes[2 * (i - Coarsest)]))
            )
            {
                return false;
            }
        }

        return true;

        bool Jumps(double step) => turn > 0 && Math.Abs(step) > turn / 4;
    }

    /// <summary>A point of the box in <see cref="Parts"/> of its sides, so that all grids give it the same bits.</summary>
    private (double X, double Y) Place(int column, int row) =>
        (_west + (_wide * column / Parts), _south + (_high * row / Parts));

    /// <summary>
    /// The largest distance in pixels at the centre of each cell and the middle of each edge, where the error is largest
    /// while the curvature hardly changes inside a cell. Infinity as soon as one is above <paramref name="hopeless"/>.
    /// </summary>
    /// <param name="next">Gets the nodes and the test points, unless it is empty.</param>
    private double Test(int points, double hopeless, MapView view, Span<double> next)
    {
        double scaleX = view.Size.Width / (view.Box.MaxX - view.Box.MinX),
            scaleY = view.Size.Height / (view.Box.MaxY - view.Box.MinY);
        var side = (2 * points) - 1;
        var step = Parts / (side - 1);
        Span<double> asked = stackalloc double[2 * side];
        var worst = 0.0;
        for (var row = 0; row < side; row++)
        {
            // In a row through nodes only the points between them are new.
            var isThroughNodes = row % 2 == 0;
            var (first, stride) = isThroughNodes ? (1, 2) : (0, 1);
            var count = isThroughNodes ? points - 1 : side;
            for (var i = 0; i < count; i++)
            {
                (asked[2 * i], asked[(2 * i) + 1]) = Place((first + (i * stride)) * step, row * step);
            }

            Exact.Apply(asked[..(2 * count)]);
            for (var i = 0; i < count; i++)
            {
                var column = first + (i * stride);
                int left = Math.Min(column / 2, points - 2),
                    below = Math.Min(row / 2, points - 2);
                var (x, y) = Between(points, left, below, (column / 2.0) - left, (row / 2.0) - below);
                var error = double.Hypot((x - asked[2 * i]) * scaleX, (y - asked[(2 * i) + 1]) * scaleY);
                if (!(error <= hopeless))
                {
                    return double.PositiveInfinity; // also where a test point has no place
                }

                worst = Math.Max(worst, error);
                if (!next.IsEmpty)
                {
                    asked.Slice(2 * i, 2).CopyTo(next[(2 * ((row * side) + column))..]);
                }
            }

            for (var node = 0; isThroughNodes && !next.IsEmpty && node < points; node++)
            {
                _nodes.AsSpan(2 * ((row / 2 * points) + node), 2).CopyTo(next[(2 * ((row * side) + (2 * node)))..]);
            }
        }

        return worst;
    }
}
