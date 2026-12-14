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
        ["QUERY"] = "Use FILTER.",
        ["CQL_FILTER"] = "Use FILTER with a filter in XML.",
        ["FEATUREID"] = NoReplacement,
        ["RESOURCEID"] = NoReplacement,
        ["MAXFEATURES"] = "Use COUNT.",
        ["SORTBY"] = NoReplacement,
        ["VIEWPARAMS"] = NoReplacement,
        ["STOREDQUERY_ID"] = NoReplacement,
        ["ALIASES"] = NoReplacement,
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
        return _replacements.TryGetValue(name, out var replacement)
            ? Refuse(name, $"{name} is not supported. {replacement}")
            : null;
    }

    private static WfsException Refuse(string name, string text) => new(WfsException.OptionNotSupported, name, text);
}
