using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms;

/// <summary>The scale of a map as OGC 06-042, 7.2.4.6.9 defines it.</summary>
internal static class MapScale
{
    private const double MetresPerPixel = 0.00028;

    /// <summary>One degree on the equator of WGS 84, about 111,319.49 m: 6378137 x 2 x pi / 360.</summary>
    private const double MetresPerDegree = 6378137 * Math.PI / 180;

    // The same paragraph asks for control of rounding errors and names 1e-6. The value is moved to the
    // whole number next to it, so that "from" stays included and "to" stays excluded.
    private const double Epsilon = 1e-6;

    /// <summary>Metres of one unit of the CRS, as the scale counts them.</summary>
    public static double MetresPerUnit(Crs crs) => crs.IsGeographic ? MetresPerDegree : crs.MetresPerUnit;

    /// <summary>
    /// The scale as WMS 1.1.1 writes it (OGC 01-068r3, 7.1.4.5.8): the diagonal of one pixel in metres on the
    /// ground, not the denominator. 1:25,000 is about 9.9.
    /// </summary>
    public static double PixelDiagonal(double denominator) => denominator * MetresPerPixel * Math.Sqrt(2);

    /// <summary>
    /// Width of the box in metres / (pixels x 0.00028). Latitude is ignored, also in EPSG:3857.
    /// </summary>
    public static double Denominator(Crs crs, Box box, int width)
    {
        var scale = (box.MaxX - box.MinX) * MetresPerUnit(crs) / (width * MetresPerPixel);
        var whole = Math.Round(scale);
        return Math.Abs(scale - whole) < Epsilon && whole > 0 ? whole : scale;
    }
}
