using System.Globalization;
using System.Text;

namespace Mapvolt.Protocols.Wfs;

/// <summary>
/// The addresses in the head of a page. Raw query in, complete address out. The pairs of the query stay as the client
/// sent them, byte for byte and in their order: what worked once works again, and the address does not grow. Only
/// STARTINDEX, COUNT and key leave, and RESULTTYPE for the link of hits; then COUNT and STARTINDEX follow.
/// </summary>
internal static class PageLinks
{
    public static string Schema(string address, FeatureType type) =>
        $"{address}/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType&TYPENAMES={FeatureTypes.Prefix}:"
        + Uri.EscapeDataString(type.Definition.Name);

    /// <param name="query">As ASP.NET gives it, with its question mark, or null.</param>
    /// <returns>
    /// Next: the page after this one, for hits the first page; the writer uses it only if there is more. Previous:
    /// the page before, never below 0. Both null for COUNT=0, which would ask for the same again.
    /// </returns>
    public static (string? Next, string? Previous) Of(string address, string? query, GetFeature request)
    {
        var (count, start) = (request.Count, request.StartIndex);
        if (count == 0)
        {
            return (null, null);
        }
        var kept = Kept(query, request.IsHits);
        if (request.IsHits)
        {
            return (Link(address, kept, count, start), null);
        }
        var previous = start == 0 ? null : Link(address, kept, (int)Math.Min(count, start), Math.Max(0, start - count));
        return (Link(address, kept, count, start + count), previous);
    }

    private static string Kept(string? query, bool isHits)
    {
        var kept = new StringBuilder();
        foreach (var pair in (query ?? "").TrimStart('?').Split('&'))
        {
            var name = Uri.UnescapeDataString(pair.Split('=')[0].Replace('+', ' '));
            var left =
                pair.Length == 0
                || name.Equals("STARTINDEX", StringComparison.OrdinalIgnoreCase)
                || name.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                || name.Equals("key", StringComparison.OrdinalIgnoreCase)
                || (isHits && name.Equals("RESULTTYPE", StringComparison.OrdinalIgnoreCase));
            if (!left)
            {
                kept.Append(pair).Append('&');
            }
        }
        return kept.ToString();
    }

    private static string Link(string address, string kept, int count, long start) =>
        string.Create(CultureInfo.InvariantCulture, $"{address}/wfs?{kept}COUNT={count}&STARTINDEX={start}");
}
