namespace Mapvolt.Protocols.Wfs;

/// <summary>The addresses in the head of a page. Raw query in, complete address out. Part 10a builds it.</summary>
internal static class PageLinks
{
    public static string Schema(string address, FeatureType type) =>
        throw new NotImplementedException("Part 10a builds PageLinks.");

    public static (string? Next, string? Previous) Of(string address, string? query, GetFeature request) =>
        throw new NotImplementedException("Part 10a builds PageLinks.");
}
