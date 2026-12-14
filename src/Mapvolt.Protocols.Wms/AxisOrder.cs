using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms;

/// <summary>Four numbers as they stand in a BBOX or BoundingBox: first axis, second axis, first axis, second axis.</summary>
internal readonly record struct AxisBox(double MinFirst, double MinSecond, double MaxFirst, double MaxSecond);

/// <summary>
/// The only place of this module that knows axis order. Inside the server every box is east first.
/// WMS 1.3.0 (OGC 06-042, 6.7.4 and 7.3.3.6) follows the definition of the CRS.
/// WMS 1.1.1 (OGC 01-068r3, 6.5.5.1) is always east first.
/// </summary>
internal static class AxisOrder
{
    public static bool IsNorthFirst(Crs crs, WmsVersion version) => version == WmsVersion.V130 && crs.NorthFirst;

    public static Box Read(AxisBox box, Crs crs, WmsVersion version) =>
        IsNorthFirst(crs, version)
            ? new Box(box.MinSecond, box.MinFirst, box.MaxSecond, box.MaxFirst)
            : new Box(box.MinFirst, box.MinSecond, box.MaxFirst, box.MaxSecond);

    public static AxisBox Write(Box box, Crs crs, WmsVersion version) =>
        IsNorthFirst(crs, version)
            ? new AxisBox(box.MinY, box.MinX, box.MaxY, box.MaxX)
            : new AxisBox(box.MinX, box.MinY, box.MaxX, box.MaxY);
}
