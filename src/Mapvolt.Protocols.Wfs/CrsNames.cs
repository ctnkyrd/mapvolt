using System.Collections.Immutable;
using System.Globalization;
using Mapvolt.Core;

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

    /// <summary>The systems of a type in the order of the Capabilities: the table's, EPSG:4326, EPSG:3857, CRS:84, each once.</summary>
    public static ImmutableArray<string> Offered(FeatureType type) => throw new NotImplementedException();

    /// <summary>A name of SRSNAME, BBOX or Envelope, compared exactly. Null: not offered for this type.</summary>
    public static AnswerCrs? Find(FeatureType type, string name, IProjection projection) =>
        throw new NotImplementedException();

    /// <summary>The system of the table, as URN.</summary>
    public static AnswerCrs Default(FeatureType type) => throw new NotImplementedException();

    /// <summary>The two systems have the same numbers while longitude stands first.</summary>
    public static bool IsWgs84(string id) => id is "EPSG:4326" or Crs84;
}
