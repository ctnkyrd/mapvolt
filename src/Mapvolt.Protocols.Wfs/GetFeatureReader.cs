using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Mapvolt.Core;
using Mapvolt.Engine;

namespace Mapvolt.Protocols.Wfs;

/// <summary>
/// Steps 5 to 8 of a GetFeature: what the request asks for, checked in their order. Every mistake that the client can
/// correct comes before an outage, and nothing here waits for memory, a slot or the database.
/// </summary>
internal sealed class GetFeatureReader(IProjection projection)
{
    /// <summary>The highest COUNT is the larger of this and limits.page_features.</summary>
    private const int HighestCount = 100_000;

    private readonly PerSnapshot<FrozenDictionary<string, UnavailableLayer>> _away = new(FeatureTypes.AwayByName);

    /// <param name="client">A client of the snapshot. Null: nobody, who gets only what is public.</param>
    public GetFeature Read(WfsParameters parameters, Snapshot snapshot, string? client = null)
    {
        // 5. The layer, by the right of the client and before every other value that names it.
        var type = TypeOf(parameters, snapshot, client);

        // 6. What needs no table.
        var format = parameters.Optional(WfsParameter.OutputFormat);
        var isJson = format is not null && OutputFormats.IsJson(format);
        if (format is not null && !isJson && !OutputFormats.IsGml(format))
        {
            throw Invalid(
                WfsParameter.OutputFormat,
                $"OUTPUTFORMAT {RequestText.Quote(format)} is not offered for GetFeature. "
                    + $"Use {OutputFormats.Gml} or {OutputFormats.GeoJson}."
            );
        }
        var isHits = IsHits(parameters.Optional(WfsParameter.ResultType));
        var highest = Math.Max(HighestCount, snapshot.Server.Limits.PageFeatures);
        var count = parameters.Optional(WfsParameter.Count) is { } countText
            ? Number(countText, highest, WfsParameter.Count)
            : snapshot.Server.Limits.PageFeatures;
        var startText = parameters.Optional(WfsParameter.StartIndex);
        var start = startText is null ? 0 : Number(startText, long.MaxValue - count, WfsParameter.StartIndex);
        var filterText = parameters.Optional(WfsParameter.Filter);
        var boxText = parameters.Optional(WfsParameter.Bbox);
        if (filterText is not null && boxText is not null)
        {
            throw new WfsException(
                WfsException.OptionNotSupported,
                "filter",
                "Send FILTER or BBOX, not both. A box can stand in the filter."
            );
        }
        var box = boxText is null ? default : BoxNumbers(boxText);

        // 7. The layer is away.
        if (!type.IsAvailable)
        {
            var reason = snapshot.Unavailable.First(layer => layer.Definition.Name == type.Definition.Name).Reason;
            throw new MapvoltException(
                ErrorKind.SourceUnavailable,
                $"Layer {type.Definition.Name} cannot be read now. {reason} Try again later."
            );
        }

        // 8. What needs the table.
        var requested = parameters.Optional(WfsParameter.SrsName) is { } srsName
            ? CrsNames.Find(type, srsName, projection)
                ?? throw Invalid(
                    WfsParameter.SrsName,
                    $"SRSNAME {RequestText.Quote(srsName)} is not offered for layer {type.Definition.Name}. "
                        + $"Use one of {string.Join(", ", CrsNames.Offered(type).Select(CrsNames.Urn))}."
                )
            : null;
        var crs = requested ?? (isJson ? CrsNames.Find(type, CrsNames.Crs84, projection)! : CrsNames.Default(type));
        var (columns, hasGeometry) = Columns(type, parameters.Optional(WfsParameter.PropertyName));
        var placed = boxText is null ? null : Place(type, box);
        var filter = filterText is null
            ? null
            : FilterReader.Read(filterText, type, requested, projection, FeatureTypes.NamespaceOf(snapshot.Server));
        return new GetFeature(
            type,
            columns,
            hasGeometry,
            crs,
            placed,
            filter,
            count,
            start,
            HasPaging: parameters.Optional(WfsParameter.Count) is not null || startText is not null,
            isJson,
            isHits
        );
    }

    private FeatureType TypeOf(WfsParameters parameters, Snapshot snapshot, string? client)
    {
        var names = parameters.Optional(WfsParameter.TypeNames)
            ?? throw new WfsException(
                WfsException.MissingParameterValue,
                "typenames",
                "TYPENAMES is missing or empty. Name one layer, as GetCapabilities lists them."
            );
        // An empty piece is no layer; the lookup below refuses it as a name that does not exist.
        var distinct = names
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(FeatureTypes.WithoutPrefix)
            .Distinct(StringComparer.Ordinal)
            .Count();
        if (distinct > 1)
        {
            throw new WfsException(
                WfsException.OptionNotSupported,
                "typenames",
                $"TYPENAMES names {distinct} layers. GetFeature reads one layer per request; joins are not supported."
            );
        }
        var asksForKey = client is null && snapshot.Clients.Count > 0;
        var away = _away.Get(snapshot);
        return FeatureTypes.Read(names, name => FeatureTypes.Find(away, snapshot, name, client), asksForKey)[0];
    }

    private static bool IsHits(string? value) =>
        value is null || value.Equals("results", StringComparison.OrdinalIgnoreCase) ? false
        : value.Equals("hits", StringComparison.OrdinalIgnoreCase) ? true
        : throw Invalid(
            WfsParameter.ResultType,
            $"RESULTTYPE {RequestText.Quote(value)} is not offered. Use results or hits."
        );

    /// <summary>Digits only: no sign, no point, no exponent, no space. Never cut to the highest.</summary>
    private static T Number<T>(string text, T highest, WfsParameter parameter)
        where T : struct, IBinaryInteger<T>
    {
        var name = parameter.ToString().ToUpperInvariant();
        var advice =
            parameter == WfsParameter.Count
                ? "Ask for fewer features and read on with STARTINDEX."
                : "STARTINDEX and COUNT together must stay below 2^63.";
        return
            !text.AsSpan().ContainsAnyExceptInRange('0', '9')
            && T.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            && value <= highest
            ? value
            : throw Invalid(
                parameter,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{name} {RequestText.Quote(text)} is not a whole number from 0 to {highest:N0}. {advice}"
                )
            );
    }

    /// <summary>Four finite numbers, minimum first, and perhaps the name of a CRS.</summary>
    private static (double[] Numbers, string? Crs) BoxNumbers(string text)
    {
        var parts = text.Split(',');
        var numbers = new double[4];
        for (var i = 0; i < 4 && parts.Length is 4 or 5; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[i]))
            {
                numbers[i] = double.NaN;
            }
        }
        if (parts.Length is not (4 or 5) || !numbers.All(double.IsFinite))
        {
            throw Invalid(
                WfsParameter.Bbox,
                $"BBOX {RequestText.Quote(text)} is not four finite numbers and perhaps a CRS, such as 28.9,40.9,29.1,41.1,CRS:84."
            );
        }
        if (numbers[0] > numbers[2] || numbers[1] > numbers[3])
        {
            throw Invalid(
                WfsParameter.Bbox,
                "BBOX has a minimum above its maximum. Write the minimum first. A box across 180 degrees must be sent as two requests, one box on each side."
            );
        }
        return (numbers, parts.Length == 5 ? parts[4] : null);
    }

    /// <summary>Without a CRS the numbers count in the CRS of the table in EPSG order, whatever SRSNAME says.</summary>
    private PlacedBox Place(FeatureType type, (double[] Numbers, string? Crs) box)
    {
        var crs = box.Crs is null
            ? CrsNames.Default(type)
            : CrsNames.Find(type, box.Crs, projection)
                ?? throw Invalid(
                    WfsParameter.Bbox,
                    $"The CRS {RequestText.Quote(box.Crs)} of BBOX is not offered for layer {type.Definition.Name}. "
                        + $"Use one of {string.Join(", ", CrsNames.Offered(type).Select(CrsNames.Urn))}."
                );
        var n = box.Numbers;
        return new PlacedBox(
            crs.Crs,
            crs.NorthFirst ? new Box(n[1], n[0], n[3], n[2]) : new Box(n[0], n[1], n[2], n[3])
        );
    }

    /// <summary>
    /// The columns in the order of the schema. One pair of parentheses around the whole value is cut; <c>*</c> means
    /// all. Every other entry is a name, also an empty one, and must exist.
    /// </summary>
    private static (ImmutableArray<AttributeColumn> Columns, bool HasGeometry) Columns(FeatureType type, string? value)
    {
        if (value is not null && value.StartsWith('(') && value.EndsWith(')'))
        {
            value = value[1..^1];
        }
        if (value is null or "*")
        {
            return (type.Columns, true);
        }
        var chosen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in value.Split(','))
        {
            var property = type.Find(name)
                ?? throw Invalid(
                    WfsParameter.PropertyName,
                    $"Layer {type.Definition.Name} has no property {RequestText.Quote(name)}."
                );
            chosen.Add(property.Name);
        }
        return (
            [.. type.Columns.Where(column => chosen.Contains(column.Name))],
            type.Geometry is { } geometry && chosen.Contains(geometry)
        );
    }

    private static WfsException Invalid(WfsParameter parameter, string text) =>
        new(WfsException.InvalidParameterValue, WfsParameters.Locator(parameter), text);
}

/// <param name="HasPaging">COUNT or STARTINDEX was sent.</param>
internal sealed record GetFeature(
    FeatureType Type,
    ImmutableArray<AttributeColumn> Columns,
    bool HasGeometry,
    AnswerCrs Crs,
    PlacedBox? Box,
    RowFilter? Filter,
    int Count,
    long StartIndex,
    bool HasPaging,
    bool IsJson,
    bool IsHits
);
