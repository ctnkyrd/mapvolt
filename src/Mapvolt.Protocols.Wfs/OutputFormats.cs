using System.Collections.Frozen;

namespace Mapvolt.Protocols.Wfs;

/// <summary>The names of the formats, as we write them and as we read them in OUTPUTFORMAT.</summary>
internal static class OutputFormats
{
    public const string Gml = "application/gml+xml; version=3.2";
    public const string GeoJson = "application/geo+json";

    private static readonly FrozenSet<string> _gml = new[] { Gml, "text/xml; subtype=gml/3.2", "gml32" }
        .Select(Bare)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsGml(string name) => _gml.Contains(Bare(name));

    /// <summary>A plus sign in an address arrives as a space, so neither of them counts.</summary>
    private static string Bare(string name) =>
        name.Replace(" ", "", StringComparison.Ordinal).Replace("+", "", StringComparison.Ordinal);
}
