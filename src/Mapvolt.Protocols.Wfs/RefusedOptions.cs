using System.Collections.Frozen;
using Mapvolt.Engine;

namespace Mapvolt.Protocols.Wfs;

/// <summary>
/// Parameters of other servers that would change the result of GetFeature. Ignoring one returns more than the client
/// asked for, and nobody notices. Each leaves this list when it works (section 13 of the specification).
/// </summary>
internal static class RefusedOptions
{
    private const string NoReplacement = "There is no replacement.";

    private static readonly FrozenDictionary<string, string> _replacements = new Dictionary<string, string>
    {
        ["CQL_FILTER"] = "Use FILTER with a filter in XML.",
        ["FEATUREID"] = NoReplacement,
        ["RESOURCEID"] = NoReplacement,
        ["MAXFEATURES"] = "Use COUNT.",
        ["VIEWPARAMS"] = NoReplacement,
        ["STOREDQUERY_ID"] = NoReplacement,
        ["ALIASES"] = NoReplacement,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>Texts of their own, for programs that send these as recorded.</summary>
    private static readonly FrozenDictionary<string, string> _texts = new Dictionary<string, string>
    {
        ["QUERY"] = "QUERY is not supported. Send the filter as FILTER; OWSLib sends it as QUERY with GET.",
        ["SORTBY"] =
            "SORTBY is not supported. Sort after reading; for ogr2ogr -sql with ORDER BY, add -dialect OGRSQL.",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private const string Resolve = "RESOLVE";

    /// <summary>The error for this parameter, or null if it is none of them. An empty value counts as not sent.</summary>
    /// <param name="name">As the client wrote it; the locator shows it so that the client finds it.</param>
    public static WfsException? Check(string name, string value)
    {
        if (value.Length == 0)
        {
            return null;
        }
        if (name.Equals(Resolve, StringComparison.OrdinalIgnoreCase))
        {
            return value.Equals("none", StringComparison.OrdinalIgnoreCase)
                ? null
                : Refuse(name, $"{name}={RequestText.Quote(value)} is not supported. Use RESOLVE=none.");
        }
        if (_texts.TryGetValue(name, out var text))
        {
            return Refuse(name, text);
        }
        return _replacements.TryGetValue(name, out var replacement)
            ? Refuse(name, $"{name} is not supported. {replacement}")
            : null;
    }

    private static WfsException Refuse(string name, string text) => new(WfsException.OptionNotSupported, name, text);
}
