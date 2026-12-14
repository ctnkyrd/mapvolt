using System.Globalization;

namespace Mapvolt.Protocols.Wfs;

/// <summary>The names of coordinate systems in the documents of WFS.</summary>
internal static class CrsNames
{
    public const string Crs84 = "CRS:84";

    public static string Urn(string id) =>
        id == Crs84 ? "urn:ogc:def:crs:OGC:1.3:CRS84"
        : id.StartsWith("EPSG:", StringComparison.Ordinal)
        && int.TryParse(id.AsSpan(5), CultureInfo.InvariantCulture, out var code)
            ? $"urn:ogc:def:crs:EPSG::{code}"
        : throw new InvalidOperationException($"{id} is no system of EPSG, so it has no URN here.");

    /// <summary>The two systems have the same numbers while longitude stands first.</summary>
    public static bool IsWgs84(string id) => id is "EPSG:4326" or Crs84;
}
