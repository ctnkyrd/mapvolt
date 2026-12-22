using Mapvolt.Core;

namespace Mapvolt.Projection;

/// <summary>
/// Which turn the longitude of a vertex belongs to, for the rows of one picture. The exact way gives a number within half
/// a turn of 0. In the picture a shape must stay in one piece: each longitude goes on from the one before, and then the
/// whole moves by full turns to where the picture is.
/// </summary>
/// <remarks>
/// Within 1 degree of a pole neighbours can have any longitude. A line or polygon that reaches into that area would be
/// drawn wrongly, so the map ends with an error. If all of a row lies there and the picture ends before, nothing of it
/// is in the picture: see <see cref="IsBeyond"/>.
/// </remarks>
internal sealed class Longitudes
{
    private const double PolarLatitude = 89;
    private const double MetresPerLatitude = 111_000;

    // In a table in degrees an edge shows how far it goes. A piece only has to be well below half a turn.
    private const double LongestDegrees = 45;

    private const double LongestMetres = 1e6;

    /// <summary>
    /// Never cut. From outside the polar area it is at most half the way to the pole, so no step can hide a turn.
    /// </summary>
    private const double ShortMetres = 55_000;

    private const int MostPieces = 256;

    /// <summary>1,000 km halved five times is less than <see cref="ShortMetres"/>.</summary>
    private const int MostHalvings = 5;

    /// <summary>Where vertices lie. A set, for all of a row.</summary>
    [Flags]
    private enum Areas
    {
        None = 0,
        Between = 1,
        North = 2,
        South = 4,
    }

    /// <summary>A point on an edge: how far along it, from 0 to 1, and its place as the exact way gave it.</summary>
    private readonly record struct Cut(double Part, double X, double Y);

    private readonly PointGrid _grid;
    private readonly IExactPoints _exact;
    private readonly double _turn; // map units of 360 degrees, 0 if the map has no longitudes
    private readonly bool _isMercator; // the map; otherwise it is in degrees
    private readonly double _polar; // map units of 89 degrees north
    private readonly Areas _shown; // the polar areas that the picture reaches
    private readonly bool _isInDegrees; // the table
    private readonly double _metres; // of a table unit; in degrees not used
    private readonly double _short2; // table units, squared: the longest edge that is never cut
    private bool? _hasPolarArea;
    private Areas _row;

    public Longitudes(PointGrid grid, MapView view)
    {
        _grid = grid;
        _exact = grid.Exact;
        _turn = PointGrid.TurnOf(view.Crs);
        _isMercator = !view.Crs.IsGeographic;
        _polar = _isMercator ? Mercator.Y(PolarLatitude) : PolarLatitude;
        _shown =
            (view.Box.MaxY > _polar ? Areas.North : Areas.None) | (view.Box.MinY < -_polar ? Areas.South : Areas.None);

        _isInDegrees = _exact.Table.IsGeographic;
        _metres = _exact.Table.MetresPerUnit;
        var longest = _isInDegrees ? LongestDegrees : ShortMetres / _metres;
        _short2 = longest * longest;
        _hasPolarArea = _isInDegrees ? null : true;
    }

    /// <summary>
    /// The last ring lies in a polar area that the picture does not reach, like all of its row so far. Its longitudes are
    /// not to be used: a wide line could still reach into the picture at a wrong place.
    /// </summary>
    public bool IsBeyond { get; private set; }

    /// <summary>The next ring belongs to another row.</summary>
    public void NextRow() => _row = Areas.None;

    /// <summary>
    /// One ring, line or multipoint from table units to map units. Points move one by one. If one vertex of a line or
    /// ring is positive infinity in both numbers, the shape is not to be drawn.
    /// </summary>
    /// <param name="near">The centre of the picture, or for a hole the centre of its shell.</param>
    /// <returns>The centre of the box in x, for the holes of this shell.</returns>
    /// <exception cref="MapvoltException">The shape reaches into a polar area, or goes around a pole.</exception>
    public double Apply(ReadOnlySpan<double> ring, Span<double> target, GeometryKind kind, double near)
    {
        IsBeyond = false;
        _grid.Apply(ring, target);
        if (_turn == 0 || target.IsEmpty)
        {
            return near;
        }

        if (kind == GeometryKind.Point)
        {
            for (var i = 0; i < target.Length; i += 2)
            {
                Move(target.Slice(i, 2), target[i], near);
            }

            return near;
        }

        var areas = Areas.None;
        for (var i = 1; i < target.Length; i += 2)
        {
            if (!double.IsFinite(target[i]))
            {
                return near;
            }

            areas |= AreaOf(target[i]);
        }

        _row |= areas;
        if (_row != Areas.Between)
        {
            // Only a row that lies wholly at one pole can be outside the picture.
            IsBeyond = _row is Areas.North or Areas.South && (_row & _shown) == 0;
            return IsBeyond ? near : throw AtPole();
        }

        if (!TryContinue(ring, target, out var middle))
        {
            return near;
        }

        var isClosed = ring[..2].SequenceEqual(ring[^2..]);
        if (kind == GeometryKind.Polygon && isClosed && Math.Abs(target[^2] - target[0]) > _turn / 2)
        {
            throw AtPole(); // it goes around
        }

        return Move(target, middle, near);
    }

    /// <summary>The reason only: whoever puts the map together knows the layer.</summary>
    private static MapvoltException AtPole() =>
        new(
            ErrorKind.InvalidParameter,
            "a line or polygon in this area reaches within 1 degree of a pole, or goes around it"
        );

    private Areas AreaOf(double y) =>
        Math.Abs(y) <= _polar || !HasPolarArea(y) ? Areas.Between
        : y > 0 ? Areas.North
        : Areas.South;

    /// <summary>
    /// A table in degrees has a longitude also at a pole, and a frame around the world is fine. But a change of the datum
    /// moves the pole, and then all its longitudes become one. So two places at the pole are asked, once.
    /// </summary>
    private bool HasPolarArea(double y)
    {
        if (_hasPolarArea is { } known)
        {
            return known;
        }

        var pole = y > 0 ? 90.0 : -90.0;
        Span<double> asked = [0, pole, 90, pole];
        _exact.Apply(asked);
        var step = asked[2] - asked[0];
        var isKept = Math.Abs(step + Turns(-step) - (_turn / 4)) < _turn * 1e-6; // false for a pole without a place
        _hasPolarArea = !isKept;
        return !isKept;
    }

    /// <summary>
    /// Each longitude goes on from the one before. False if an edge cannot be followed: its end is then without a place.
    /// </summary>
    /// <param name="middle">The centre of the box in x.</param>
    private bool TryContinue(ReadOnlySpan<double> ring, Span<double> target, out double middle)
    {
        double least = target[0],
            most = target[0],
            last = target[0], // as the exact way gave it
            moved = 0;
        for (var i = 2; i < target.Length; i += 2)
        {
            var x = target[i];
            double wide = ring[i] - ring[i - 2],
                high = ring[i + 1] - ring[i - 1];
            double turns;
            if ((wide * wide) + (high * high) <= _short2)
            {
                turns = Step(last, x);
            }
            else if (!TryFollow(ring.Slice(i - 2, 4), new(0, last, target[i - 1]), new(1, x, target[i + 1]), out turns))
            {
                target[i] = target[i + 1] = double.PositiveInfinity;
                middle = 0;
                return false;
            }

            moved += turns;
            last = x;
            target[i] = x + moved;
            least = Math.Min(least, target[i]);
            most = Math.Max(most, target[i]);
        }

        middle = (least + most) / 2;
        return true;
    }

    /// <summary>
    /// The full turns to add behind a long edge. Its ends do not tell how often it goes around, so it is asked in equal
    /// pieces. False if it has more than 256, or a point on it has no place.
    /// </summary>
    /// <param name="edge">Both ends in table units.</param>
    private bool TryFollow(ReadOnlySpan<double> edge, Cut from, Cut to, out double turns)
    {
        turns = 0;
        var length = double.Hypot(edge[2] - edge[0], edge[3] - edge[1]) * (_isInDegrees ? 1 : _metres);
        var pieces = Math.Ceiling(length / (_isInDegrees ? LongestDegrees : LongestMetres));
        if (pieces > MostPieces)
        {
            return false;
        }

        Span<double> inner = stackalloc double[2 * ((int)pieces - 1)];
        for (var i = 0; i < inner.Length; i += 2)
        {
            (inner[i], inner[i + 1]) = On(edge, ((i / 2) + 1) / pieces);
        }

        if (!inner.IsEmpty)
        {
            _exact.Apply(inner);
        }

        for (var i = 0; i < inner.Length; i += 2)
        {
            var next = new Cut(((i / 2) + 1) / pieces, inner[i], inner[i + 1]);
            if (!HasPlace(next) || !TryPiece(edge, length, from, next, ref turns))
            {
                return false;
            }

            from = next;
        }

        return TryPiece(edge, length, from, to, ref turns);
    }

    /// <summary>
    /// Halves a piece as long as it is longer than half the way from its nearer end to the pole. Seen from there it then
    /// turns by 29 degrees at most, and no step can hide a turn.
    /// </summary>
    /// <param name="length">Of the whole edge, in metres.</param>
    private bool TryPiece(ReadOnlySpan<double> edge, double length, Cut from, Cut to, ref double turns)
    {
        if (_isInDegrees)
        {
            turns += Step(from.X, to.X);
            return true;
        }

        Span<Cut> waiting = stackalloc Cut[1 + MostHalvings]; // the ends still to reach, the next one last
        Span<double> asked = stackalloc double[2];
        waiting[0] = to;
        for (var count = 1; count > 0; )
        {
            var next = waiting[count - 1];
            var metres = length * (next.Part - from.Part);
            if (metres <= ShortMetres || metres <= WayToPole(Math.Max(Math.Abs(from.Y), Math.Abs(next.Y))) / 2)
            {
                turns += Step(from.X, next.X);
                from = next;
                count--;
                continue;
            }

            var half = (from.Part + next.Part) / 2;
            (asked[0], asked[1]) = On(edge, half);
            _exact.Apply(asked);
            var cut = new Cut(half, asked[0], asked[1]);
            if (!HasPlace(cut))
            {
                return false;
            }

            waiting[count++] = cut;
        }

        return true;
    }

    private static (double X, double Y) On(ReadOnlySpan<double> edge, double part) =>
        (edge[0] + ((edge[2] - edge[0]) * part), edge[1] + ((edge[3] - edge[1]) * part));

    /// <summary>False if a point on an edge has no place. One in a polar area ends the map.</summary>
    private bool HasPlace(Cut cut)
    {
        if (!double.IsFinite(cut.Y))
        {
            return false;
        }

        return AreaOf(cut.Y) == Areas.Between ? true : throw AtPole();
    }

    /// <summary>Metres to the pole from a place this far north.</summary>
    private double WayToPole(double y) => (90 - (_isMercator ? Mercator.Latitude(y) : y)) * MetresPerLatitude;

    /// <summary>The full turns that bring a longitude nearest to the one before.</summary>
    private double Step(double from, double to)
    {
        var quarter = _turn / 4;
        if (Math.Abs(to - from) <= quarter)
        {
            return 0;
        }

        // A larger step is one that no map has away from the poles, and nobody can tell which way it goes.
        var turns = Turns(from - to);
        return Math.Abs(to + turns - from) <= quarter ? turns : throw AtPole();
    }

    /// <summary>Moves the points by full turns, their centre nearest to <paramref name="near"/>. Returns the new centre.</summary>
    private double Move(Span<double> target, double middle, double near)
    {
        var moved = Turns(near - middle);
        if (moved == 0 || !double.IsFinite(moved))
        {
            return middle; // in place, or a point that has none
        }

        for (var i = 0; i < target.Length; i += 2)
        {
            target[i] += moved;
        }

        return middle + moved;
    }

    /// <summary>The full turns nearest to a distance. Exactly half a turn is none.</summary>
    private double Turns(double distance) => Math.Round(distance / _turn) * _turn;
}
