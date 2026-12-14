namespace Mapvolt.Projection;

/// <summary>
/// The closed formula between degrees and EPSG:3857 (EPSG method 1024, Popular Visualisation Pseudo Mercator):
/// a sphere with the radius of the WGS 84 equator. Longitudes are not wrapped, so a shape that crosses
/// 180 degrees stays in one piece. PROJ wraps them.
/// </summary>
internal static class Mercator
{
    public const double Radius = 6378137.0;

    /// <summary>Metres of one degree on the equator: the factor that the scale of a map uses.</summary>
    public const double MetresPerDegree = Radius * Math.PI / 180.0;

    private const double DegreesToRadians = Math.PI / 180.0;
    private const double RadiansToDegrees = 180.0 / Math.PI;

    /// <summary>TWKB rounds, so a pole may arrive a little beyond 90 degrees.</summary>
    private const double PoleSlack = 1e-9;

    public static double X(double longitude) => longitude * MetresPerDegree;

    /// <summary>
    /// NaN beyond the poles: there the formula would give a plausible number on the wrong side of the world.
    /// The pole itself gives a finite number, about 242,000 km, as in PROJ.
    /// </summary>
    public static double Y(double latitude)
    {
        if (Math.Abs(latitude) > 90.0)
        {
            if (!(Math.Abs(latitude) <= 90.0 + PoleSlack))
            {
                return double.NaN;
            }

            latitude = Math.CopySign(90.0, latitude);
        }

        return Radius * Math.Asinh(Math.Tan(latitude * DegreesToRadians));
    }

    public static double Longitude(double x) => x / MetresPerDegree;

    public static double Latitude(double y) => Math.Atan(Math.Sinh(y / Radius)) * RadiansToDegrees;
}
