using System.Collections.Frozen;
using Mapvolt.Engine;
using Microsoft.AspNetCore.WebUtilities;

namespace Mapvolt.Protocols.Wfs;

internal enum WfsParameter
{
    Service,
    Request,
    Version,
    AcceptVersions,

    /// <summary>TYPENAMES of 2.0 and TYPENAME of 1.x are one parameter. QGIS sends both.</summary>
    TypeNames,
    OutputFormat,
    ResultType,
    SrsName,
    Bbox,
    Filter,
    PropertyName,
    Count,
    StartIndex,
}

/// <summary>
/// The parameters of one request by name. Rules of section 13: names ignore case, equal repeats count once,
/// different values are an error, unknown parameters are ignored, an empty value counts as not sent. NAMESPACE and
/// NAMESPACES are unknown on purpose.
/// </summary>
internal sealed class WfsParameters
{
    /// <summary>Longest query that is read. Kestrel ends at 8 KB for the whole request line by default.</summary>
    public const int LongestQuery = 32 * 1024;

    private static readonly FrozenDictionary<string, WfsParameter> _byName = new Dictionary<string, WfsParameter>
    {
        ["SERVICE"] = WfsParameter.Service,
        ["REQUEST"] = WfsParameter.Request,
        ["VERSION"] = WfsParameter.Version,
        ["ACCEPTVERSIONS"] = WfsParameter.AcceptVersions,
        ["TYPENAMES"] = WfsParameter.TypeNames,
        ["TYPENAME"] = WfsParameter.TypeNames,
        ["OUTPUTFORMAT"] = WfsParameter.OutputFormat,
        ["RESULTTYPE"] = WfsParameter.ResultType,
        ["SRSNAME"] = WfsParameter.SrsName,
        ["BBOX"] = WfsParameter.Bbox,
        ["FILTER"] = WfsParameter.Filter,
        ["PROPERTYNAME"] = WfsParameter.PropertyName,
        ["COUNT"] = WfsParameter.Count,
        ["STARTINDEX"] = WfsParameter.StartIndex,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private readonly string?[] _values = new string?[(int)WfsParameter.StartIndex + 1]; // the last of the list
    private WfsException? _error;

    private WfsParameters() { }

    /// <summary>The first parameter of the refused list that has a value, in the order of the query.</summary>
    public WfsException? Refusal { get; private set; }

    /// <summary>Never throws; see <see cref="Check"/>.</summary>
    public static WfsParameters Read(string? query)
    {
        var result = new WfsParameters();
        if (query is { Length: > LongestQuery })
        {
            result._error = TooLong(query);
            return result;
        }
        foreach (var pair in new QueryStringEnumerable(query))
        {
            var name = pair.DecodeName().ToString();
            var value = pair.DecodeValue().ToString();
            if (_byName.TryGetValue(name, out var parameter))
            {
                result.Add(parameter, value);
            }
            else
            {
                result.Refusal ??= RefusedOptions.Check(name, value);
            }
        }
        return result;
    }

    /// <summary>The locator in errors: the name in lower case, but srsName as the standard writes it.</summary>
    public static string Locator(WfsParameter parameter) =>
        parameter == WfsParameter.SrsName ? "srsName" : parameter.ToString().ToLowerInvariant();

    /// <summary>
    /// Long queries are long filters: QGIS sends one value per category of a style. The text names the way out, and
    /// counts the question mark, as the query arrives.
    /// </summary>
    private static WfsException TooLong(string query)
    {
        var (filter, other) = (0, 0);
        foreach (var pair in new QueryStringEnumerable(query))
        {
            if (pair.DecodeName().Span.Equals("FILTER", StringComparison.OrdinalIgnoreCase))
            {
                filter += pair.EncodedValue.Length;
            }
            else
            {
                other = Math.Max(other, pair.EncodedValue.Length);
            }
        }
        return new WfsException(
            WfsException.InvalidParameterValue,
            filter > other ? "filter" : null,
            $"The query has {query.Length} characters, FILTER {filter} of them. The limit is {LongestQuery} (32 KB). "
                + "Use a filter with fewer values, for example fewer categories, or put the selection into the filter "
                + "of the layer on the server."
        );
    }

    /// <summary>Throws the first error found while reading.</summary>
    public void Check()
    {
        if (_error is not null)
        {
            throw _error;
        }
    }

    /// <summary>The value, or null if the parameter is missing or empty.</summary>
    public string? Optional(WfsParameter parameter) => _values[(int)parameter] is { Length: > 0 } value ? value : null;

    private void Add(WfsParameter parameter, string value)
    {
        ref var known = ref _values[(int)parameter];
        if (known is null)
        {
            known = value;
            return;
        }
        var ignoreCase = parameter is WfsParameter.Service or WfsParameter.Request;
        if (!known.Equals(value, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            var name = parameter.ToString().ToUpperInvariant();
            _error ??= new WfsException(
                WfsException.InvalidParameterValue,
                Locator(parameter),
                $"{name} is given more than once with different values, {RequestText.Quote(known)} "
                    + $"and {RequestText.Quote(value)}. Send it once."
            );
        }
    }
}
