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

    private const string Epsg = "EPSG:";

    /// <summary>The forms of section 5 of the specification; only the first two follow the order of EPSG.</summary>
    private static readonly string[] _epsgForms =
    [
        "urn:ogc:def:crs:EPSG::",
        "http://www.opengis.net/def/crs/EPSG/0/",
        Epsg,
        "http://www.opengis.net/gml/srs/epsg.xml#",
    ];

    private static readonly string[] _crs84Forms =
    [
        "urn:ogc:def:crs:OGC:1.3:CRS84",
        "http://www.opengis.net/def/crs/OGC/1.3/CRS84",
        "OGC:CRS84",
        Crs84,
    ];

    /// <summary>The systems of a type in the order of the Capabilities: the table's, EPSG:4326, EPSG:3857, CRS:84, each once.</summary>
    public static ImmutableArray<string> Offered(FeatureType type) =>
        [.. new[] { type.CrsId, "EPSG:4326", "EPSG:3857", Crs84 }.Distinct()];

    /// <summary>A name of SRSNAME, BBOX or Envelope, compared exactly. Null: not offered for this type.</summary>
    public static AnswerCrs? Find(FeatureType type, string name, IProjection projection)
    {
        var (id, northFirst) = _crs84Forms.Contains(name) ? (Crs84, false) : EpsgOf(name);
        if (id is null || !Offered(type).Contains(id))
        {
            return null;
        }
        // The projection may not know the system of the table, which comes from the database.
        var crs = id == type.CrsId ? TableOf(type) : projection.Resolve(id);
        return new AnswerCrs(crs, name, northFirst && crs.NorthFirst);
    }

    /// <summary>The system of the table, as URN.</summary>
    public static AnswerCrs Default(FeatureType type)
    {
        var crs = TableOf(type);
        return new AnswerCrs(crs, Urn(crs.Id), crs.NorthFirst);
    }

    /// <summary>The digits as EPSG writes them: no sign, no zero in front, no other digits than 0 to 9.</summary>
    private static (string? Id, bool NorthFirst) EpsgOf(string name)
    {
        for (var form = 0; form < _epsgForms.Length; form++)
        {
            if (!name.StartsWith(_epsgForms[form], StringComparison.Ordinal))
            {
                continue;
            }
            var digits = name.AsSpan(_epsgForms[form].Length);
            var plain = digits is [>= '1' and <= '9', ..] && !digits.ContainsAnyExceptInRange('0', '9');
            return plain && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out _)
                ? (Epsg + digits.ToString(), form < 2)
                : (null, false);
        }
        return (null, false);
    }

    private static Crs TableOf(FeatureType type) =>
        type.Layer?.Facts.Crs
        ?? throw new InvalidOperationException($"Layer {type.Definition.Name} is away, so its system is not known.");

    /// <summary>The two systems have the same numbers while longitude stands first.</summary>
    public static bool IsWgs84(string id) => id is "EPSG:4326" or Crs84;
}
