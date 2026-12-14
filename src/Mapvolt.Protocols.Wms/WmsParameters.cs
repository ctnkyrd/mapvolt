using System.Collections.Frozen;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.WebUtilities;

namespace Mapvolt.Protocols.Wms;

internal enum WmsParameter
{
    Service,
    Request,
    Version,

    /// <summary>The name of VERSION in WMS 1.0.0. Only GetCapabilities reads it.</summary>
    WmtVer,
    Layers,
    Styles,
    Crs,
    Srs,
    Bbox,
    Width,
    Height,
    Format,
    Transparent,
    BgColor,
}

/// <summary>
/// The parameters of one request by name. Rules of section 13: names ignore case, equal repeats count once,
/// different values are an error, unknown parameters are ignored. EXCEPTIONS, DPI, MAP_RESOLUTION and
/// FORMAT_OPTIONS have no effect here and therefore count as unknown.
/// </summary>
internal sealed class WmsParameters
{
    /// <summary>Longest query that is read. Kestrel ends at 8 KB for the whole request line by default.</summary>
    public const int LongestQuery = 32 * 1024;

    private static readonly FrozenDictionary<string, WmsParameter> ByName = Enum.GetValues<WmsParameter>()
        .ToFrozenDictionary(NameOf, p => p, StringComparer.OrdinalIgnoreCase);

    private readonly string?[] _values = new string?[ByName.Count];
    private MapvoltException? _error;

    private WmsParameters() { }

    /// <summary>The form of error answers: 1.1.1 only if the request says so.</summary>
    public WmsVersion ErrorForm => _values[(int)WmsParameter.Version] == "1.1.1" ? WmsVersion.V111 : WmsVersion.V130;

    public static string NameOf(WmsParameter parameter) => parameter.ToString().ToUpperInvariant();

    /// <summary>Never throws, so that the version is known before the first error is written. See <see cref="Check"/>.</summary>
    public static WmsParameters Read(string? query)
    {
        var result = new WmsParameters();
        if (query is { Length: > LongestQuery })
        {
            result._error = new MapvoltException(
                ErrorKind.InvalidParameter,
                $"The query has {query.Length} characters. The limit is {LongestQuery}. Ask for fewer layers."
            );
            return result;
        }
        foreach (var pair in new QueryStringEnumerable(query))
        {
            if (ByName.TryGetValue(pair.DecodeName().ToString(), out var parameter))
            {
                result.Add(parameter, pair.DecodeValue().ToString());
            }
        }
        return result;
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
    public string? Optional(WmsParameter parameter) => _values[(int)parameter] is { Length: > 0 } value ? value : null;

    /// <param name="example">What to add, for the error text.</param>
    public string Required(WmsParameter parameter, string example) =>
        Optional(parameter)
        ?? throw new MapvoltException(
            ErrorKind.MissingParameter,
            $"{NameOf(parameter)} is missing or empty. Add {example}."
        );

    private void Add(WmsParameter parameter, string value)
    {
        ref var known = ref _values[(int)parameter];
        if (known is null)
        {
            known = value;
            return;
        }
        var ignoreCase = parameter is WmsParameter.Service or WmsParameter.Request or WmsParameter.Format;
        if (!known.Equals(value, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            _error ??= new MapvoltException(
                ErrorKind.InvalidParameter,
                $"{NameOf(parameter)} is given more than once with different values, {RequestText.Quote(known)} "
                    + $"and {RequestText.Quote(value)}. Send it once."
            );
        }
    }
}
