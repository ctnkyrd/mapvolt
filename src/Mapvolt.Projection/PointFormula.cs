namespace Mapvolt.Projection;

/// <summary>
/// The step from table units to the units of the map, for one vertex. It takes the whole point: in a projected
/// national system each result needs both numbers. Structs, so the loop has no calls.
/// </summary>
internal interface IPointFormula
{
    static abstract (double X, double Y) Apply(double x, double y);
}

internal readonly struct LinearFormula : IPointFormula
{
    public static (double X, double Y) Apply(double x, double y) => (x, y);
}

internal readonly struct ToMercatorFormula : IPointFormula
{
    public static (double X, double Y) Apply(double x, double y) => (Mercator.X(x), Mercator.Y(y));
}

internal readonly struct FromMercatorFormula : IPointFormula
{
    public static (double X, double Y) Apply(double x, double y) => (Mercator.Longitude(x), Mercator.Latitude(y));
}

internal enum PointFormula
{
    Linear,
    ToMercator,
    FromMercator,
}
