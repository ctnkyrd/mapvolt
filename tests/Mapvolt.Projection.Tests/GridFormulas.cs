using System.Globalization;
using Mapvolt.Core;

namespace Mapvolt.Projection.Tests;

/// <summary>
/// The exact way: a closed formula in place of the wrapper around PROJ. It takes any number. One that is not finite or
/// above 1e9 never reaches the formula; like a point without a place it gives infinity in both.
/// </summary>
internal sealed class Exact(Func<double, double, (double X, double Y)> formula, Crs? table = null) : IExactPoints
{
    public static readonly Crs Degrees = new("table in degrees", true, true, 111_319, new Box(-180, -90, 180, 90));

    /// <summary>The system of the table. PROPOSED: the grid must know its unit, and only the exact way has it.</summary>
    public Crs Table { get; } = table ?? Metres(1);
    public int Calls { get; private set; }
    public int Points { get; private set; }

    public static Crs Metres(double unit) => new("table", false, false, unit, new Box(-2e7, -2e7, 2e7, 2e7));

    public (double X, double Y) At(double x, double y) =>
        Math.Abs(x) <= 1e9
        && Math.Abs(y) <= 1e9
        && formula(x, y) is var (u, v)
        && double.IsFinite(u)
        && double.IsFinite(v)
            ? (u, v)
            : (double.PositiveInfinity, double.PositiveInfinity);

    public void Apply(Span<double> xy)
    {
        Calls++;
        Points += xy.Length / 2;
        for (var i = 0; i < xy.Length; i += 2)
        {
            (xy[i], xy[i + 1]) = At(xy[i], xy[i + 1]);
        }
    }
}

/// <summary>
/// Projections of the sphere with the numbers of J. P. Snyder, "Map Projections: A Working Manual" (USGS 1395, 1987).
/// Unlike the pair of EPSG:4326 and EPSG:3857, each result needs both numbers of the point.
/// </summary>
internal static class GridFormulas
{
    public const double Radius = 6378137;
    public const double Degree = Math.PI / 180;
    public const string Metres = "EPSG:3857";
    public const string Degrees = "EPSG:4326";
    public static readonly MapView WorldInDegrees = View(new Box(-180, -90, 180, 90), 360, 180, Degrees);

    /// <summary>Degrees to EPSG:3857 (7-1, 7-2). Beyond a pole: no place.</summary>
    public static (double X, double Y) ToMetres(double lon, double lat) =>
        (lon * Degree * Radius, Math.Abs(lat) > 90 ? double.NaN : Radius * Math.Asinh(Math.Tan(lat * Degree)));

    /// <summary>Transverse Mercator (8-1, 8-3): degrees to a zone around the meridian <paramref name="middle"/>.</summary>
    public static (double X, double Y) ToZone(double middle, double lon, double lat)
    {
        var (east, north) = ((lon - middle) * Degree, lat * Degree);
        var x = Math.Atanh(Math.Cos(north) * Math.Sin(east));
        return (Radius * x, Radius * Math.Atan2(Math.Tan(north), Math.Cos(east)));
    }

    /// <summary>Back to degrees (8-6, 8-7). The longitude is not wrapped and may lie beyond 180.</summary>
    public static (double X, double Y) FromZone(double middle, double x, double y)
    {
        var (east, north) = (x / Radius, y / Radius);
        var lon = Math.Atan2(Math.Sinh(east), Math.Cos(north)) / Degree;
        return (middle + lon, Math.Asin(Math.Sin(north) / Math.Cosh(east)) / Degree);
    }

    /// <summary>Stereographic around the north pole, which lies at 0, 0 (20-14 to 20-18, k0 = 1).</summary>
    public static (double, double) FromPolar(double x, double y) =>
        (Math.Atan2(x, -y) / Degree, 90 - (2 * Math.Atan(double.Hypot(x, y) / (2 * Radius)) / Degree));

    /// <summary>The same to degrees or metres. -1 is the south pole.</summary>
    public static Exact Polar(string crs, int pole = 1) =>
        new(
            (x, y) =>
            {
                var (lon, lat) = ((double, double))FromPolar(x, y);
                return crs == Metres ? ToMetres(lon, pole * lat) : (lon, pole * lat);
            }
        );

    /// <summary>The way back (21-5, 21-6). The pole is 0, 0.</summary>
    public static (double X, double Y) ToPolar(double lon, double lat)
    {
        var far = 2 * Radius * Math.Tan((90 - lat) / 2 * Degree);
        return (far * Math.Sin(lon * Degree), -far * Math.Cos(lon * Degree));
    }

    /// <summary>Parts of one line or ring each, from longitude and latitude.</summary>
    public static double[][][] ToPolar(double[][] parts) =>
        [.. parts.Select(p => new[] { Flat(p.Length / 2, i => ToPolar(p[2 * i], p[(2 * i) + 1])) })];

    /// <summary>Mercator around 150 degrees east, like EPSG:3832, or sinusoidal (30-1, 30-2), and the ways back.</summary>
    public static (double X, double Y) ToPacific(bool sinusoidal, double lon, double lat) =>
        sinusoidal
            ? ((lon - 150) * Degree * Radius * Math.Cos(lat * Degree), lat * Degree * Radius)
            : ToMetres(lon - 150, lat);

    public static (double, double) FromPacific(bool sinusoidal, double x, double y)
    {
        var lat = sinusoidal ? y / Radius : Math.Atan(Math.Sinh(y / Radius));
        return Wrapped((150 + (x / Radius / Degree / (sinusoidal ? Math.Cos(lat) : 1)), lat / Degree), 360);
    }

    /// <summary>
    /// Lambert's conic around 0 degrees (15-1 to 15-5, one standard parallel with the sine n), its pole at 0, 0. South of
    /// the pole y is negative. The longitude is not wrapped.
    /// </summary>
    public static (double X, double Y) FromConic(double n, double x, double y) =>
        (
            Math.Atan2(x, -y) / n / Degree,
            90 - (2 * Math.Atan(Math.Pow(double.Hypot(x, y) / ConicRadius(n, 0), 1 / n)) / Degree)
        );

    /// <summary>From the pole to a parallel on that map.</summary>
    public static double ConicRadius(double n, double lat) =>
        Radius
        * (Math.Sqrt(1 - (n * n)) / n)
        * Math.Pow(Math.Tan((Math.PI / 4) + (Math.Asin(n) / 2)) * Math.Tan((90 - lat) / 2 * Degree), n);

    /// <summary>Zone 60 around 177 degrees east, to degrees or metres, and as PROJ gives it.</summary>
    public static Exact Zone60(string crs) => new((x, y) => Wrapped(InZone(crs, 177, x, y), Turn(crs)));

    public static (double X, double Y) InZone(string crs, double middle, double x, double y)
    {
        var place = FromZone(middle, x, y);
        return crs == Degrees ? place : ToMetres(place.X, place.Y);
    }

    public static double Turn(string crs) => crs == Degrees ? 360 : 2 * Math.PI * Radius;

    /// <summary>What PROJ gives: a longitude within half a turn of 0.</summary>
    public static (double, double) Wrapped((double X, double Y) place, double turn) =>
        (Math.IEEERemainder(place.X, turn), place.Y);

    /// <summary>Degrees to degrees after a change of the datum that moves the earth by 64 m: the pole lies elsewhere.</summary>
    public static Exact Shifted() =>
        new(
            (lon, lat) =>
            {
                var x = (Math.Cos(lat * Degree) * Math.Cos(lon * Degree)) + 1e-5;
                var y = Math.Cos(lat * Degree) * Math.Sin(lon * Degree);
                return (Math.Atan2(y, x) / Degree, Math.Atan2(Math.Sin(lat * Degree), double.Hypot(x, y)) / Degree);
            },
            Exact.Degrees
        );

    /// <summary>Degrees to degrees, as PROJ gives them.</summary>
    public static Exact World() =>
        new((x, y) => Math.Abs(y) > 90 ? (double.NaN, y) : Wrapped((x, y), 360), Exact.Degrees);

    /// <summary>A picture of the box of a table: the box around 33 x 33 points of it on the map.</summary>
    public static MapView Picture(Func<double, double, (double X, double Y)> formula, Box table, int width, string crs)
    {
        var (west, south, east, north) = (1e300, 1e300, -1e300, -1e300);
        for (var i = 0; i < 33 * 33; i++)
        {
            var (x, y) = formula(At(table.MinX, table.MaxX, i % 33 / 32.0), At(table.MinY, table.MaxY, i / 33 / 32.0));
            (west, east) = (Math.Min(west, x), Math.Max(east, x));
            (south, north) = (Math.Min(south, y), Math.Max(north, y));
        }

        var height = Math.Max(1, (int)Math.Round(width * (north - south) / (east - west)));
        return View(new Box(west, south, east, north), width, height, crs);
    }

    public static MapView View(Box box, int width, int height, string crs) =>
        new(new ClosedFormProjection().Resolve(crs), box, new PixelSize(width, height));

    public static double At(double from, double to, double part) => from + ((to - from) * part);

    /// <summary>Points as the server holds them: x0, y0, x1, y1 ...</summary>
    public static double[] Flat(int count, Func<int, (double X, double Y)> point) =>
        [.. Enumerable.Range(0, count).Select(point).SelectMany(p => new[] { p.X, p.Y })];

    /// <summary>"0 80, 9 80; 5 70" is two parts of numbers.</summary>
    public static double[][] Parts(string text) =>
        [
            .. text.Split(';')
                .Select(part => part.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries))
                .Select(part => part.Select(n => double.Parse(n, CultureInfo.InvariantCulture)).ToArray()),
        ];

    /// <summary>How far apart two places of the map are in the picture.</summary>
    public static double Pixels(MapView view, (double X, double Y) a, (double X, double Y) b)
    {
        var (wide, high) = (view.Box.MaxX - view.Box.MinX, view.Box.MaxY - view.Box.MinY);
        return double.Hypot((a.X - b.X) * view.Size.Width / wide, (a.Y - b.Y) * view.Size.Height / high);
    }
}
