namespace Mapvolt.Projection;

/// <summary>The step from table units to the units of the map, for one vertex. Structs, so the loop has no calls.</summary>
internal interface IAxisFormula
{
    static abstract double X(double x);
    static abstract double Y(double y);
}

internal readonly struct LinearFormula : IAxisFormula
{
    public static double X(double x) => x;

    public static double Y(double y) => y;
}

internal readonly struct ToMercatorFormula : IAxisFormula
{
    public static double X(double x) => Mercator.X(x);

    public static double Y(double y) => Mercator.Y(y);
}

internal readonly struct FromMercatorFormula : IAxisFormula
{
    public static double X(double x) => Mercator.Longitude(x);

    public static double Y(double y) => Mercator.Latitude(y);
}

internal enum AxisFormula
{
    Linear,
    ToMercator,
    FromMercator,
}
