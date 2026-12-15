using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Mapvolt.Core;
using Mapvolt.Engine;

namespace Mapvolt.Protocols.Wfs;

/// <summary>The elements of FILTER that Mapvolt reads.</summary>
internal enum FilterKind
{
    Filter,
    And,
    Or,
    Not,
    Compare,
    Like,
    Null,
    Between,
    Lower,
    Upper,
    Bbox,
    Envelope,
    Corner,
    Reference,
    Literal,
}

/// <summary>
/// The vocabulary of FILTER and what one term means: the elements and their places, the values of literals, the
/// patterns of Like and the boxes. <see cref="FilterParser"/> walks the XML and uses these. Each error has the locator
/// <c>filter</c>, and foreign text reaches it only through <see cref="RequestText.Quote"/>.
/// </summary>
internal static class FilterTerms
{
    public const string Fes = "http://www.opengis.net/fes/2.0";
    public const string Gml = "http://www.opengis.net/gml/3.2";
    public const string Gml31 = "http://www.opengis.net/gml";

    public const string NotVersion2 =
        "FILTER must be a Filter of version 2.0. Begin it with <Filter xmlns=\"http://www.opengis.net/fes/2.0\">. In OpenLayers give writeFilter the version '2.0.0'.";

    /// <summary>The spaces of XML. Only these are cut from a value, never other white space.</summary>
    public static readonly char[] White = [' ', '\t', '\r', '\n'];

    public static FilterKind? KindOf(string space, string name) =>
        (space, name) switch
        {
            (Fes, "Filter") => FilterKind.Filter,
            (Fes, "And") => FilterKind.And,
            (Fes, "Or") => FilterKind.Or,
            (Fes, "Not") => FilterKind.Not,
            (
                Fes,
                "PropertyIsEqualTo"
                    or "PropertyIsNotEqualTo"
                    or "PropertyIsLessThan"
                    or "PropertyIsGreaterThan"
                    or "PropertyIsLessThanOrEqualTo"
                    or "PropertyIsGreaterThanOrEqualTo"
            ) => FilterKind.Compare,
            (Fes, "PropertyIsLike") => FilterKind.Like,
            (Fes, "PropertyIsNull") => FilterKind.Null,
            (Fes, "PropertyIsBetween") => FilterKind.Between,
            (Fes, "LowerBoundary") => FilterKind.Lower,
            (Fes, "UpperBoundary") => FilterKind.Upper,
            (Fes, "BBOX") => FilterKind.Bbox,
            (Fes, "ValueReference") => FilterKind.Reference,
            (Fes, "Literal") => FilterKind.Literal,
            (Gml, "Envelope") => FilterKind.Envelope,
            (Gml, "lowerCorner" or "upperCorner") => FilterKind.Corner,
            _ => null,
        };

    /// <summary>Whether the schema of FES 2.0, as far as Mapvolt reads it, allows the child in the parent.</summary>
    public static bool Accepts(FilterKind parent, FilterKind child) =>
        parent switch
        {
            FilterKind.Filter or FilterKind.And or FilterKind.Or or FilterKind.Not => child
                is FilterKind.And
                    or FilterKind.Or
                    or FilterKind.Not
                    or FilterKind.Compare
                    or FilterKind.Like
                    or FilterKind.Null
                    or FilterKind.Between
                    or FilterKind.Bbox,
            FilterKind.Compare or FilterKind.Like => child is FilterKind.Reference or FilterKind.Literal,
            FilterKind.Null => child is FilterKind.Reference,
            FilterKind.Between => child is FilterKind.Reference or FilterKind.Lower or FilterKind.Upper,
            FilterKind.Lower or FilterKind.Upper => child is FilterKind.Literal,
            FilterKind.Bbox => child is FilterKind.Reference or FilterKind.Envelope,
            FilterKind.Envelope => child is FilterKind.Corner,
            _ => false,
        };

    /// <summary>The error of an element without its parts.</summary>
    public static WfsException Needs(FilterKind kind, string name) =>
        Parsing(
            kind switch
            {
                FilterKind.Filter or FilterKind.Not => $"FILTER needs exactly one condition in {name}.",
                FilterKind.And or FilterKind.Or => $"FILTER needs conditions in {name}.",
                FilterKind.Compare or FilterKind.Like => $"FILTER needs one ValueReference and one Literal in {name}.",
                FilterKind.Null => "FILTER needs one ValueReference in PropertyIsNull.",
                FilterKind.Between =>
                    "FILTER needs one ValueReference, one LowerBoundary and one UpperBoundary in PropertyIsBetween.",
                FilterKind.Lower or FilterKind.Upper => $"FILTER needs one Literal in {name}.",
                FilterKind.Bbox => "FILTER needs one Envelope in BBOX, after one ValueReference or none.",
                _ => "FILTER needs one lowerCorner and then one upperCorner in the Envelope.",
            }
        );

    /// <summary>The operator of a comparison; with the literal first it turns round.</summary>
    public static CompareOperator OperatorOf(string name, bool literalFirst) =>
        (name, literalFirst) switch
        {
            ("PropertyIsEqualTo", _) => CompareOperator.Equal,
            ("PropertyIsNotEqualTo", _) => CompareOperator.NotEqual,
            ("PropertyIsLessThan", false) or ("PropertyIsGreaterThan", true) => CompareOperator.Less,
            ("PropertyIsGreaterThan", false) or ("PropertyIsLessThan", true) => CompareOperator.Greater,
            ("PropertyIsLessThanOrEqualTo", false) or ("PropertyIsGreaterThanOrEqualTo", true) =>
                CompareOperator.LessOrEqual,
            _ => CompareOperator.GreaterOrEqual,
        };

    /// <summary>The attribute matchCase as xs:boolean; without it, true.</summary>
    public static bool MatchCase(string? value) =>
        value switch
        {
            null or "true" or "1" => true,
            "false" or "0" => false,
            _ => throw Invalid($"FILTER has matchCase {RequestText.Quote(value)}. Write true or false."),
        };

    /// <summary>A property that can be compared: not the geometry, not a duration, bytes or JSON.</summary>
    public static Property Comparable(Property property) =>
        property.Type is null or AttributeType.Duration or AttributeType.Bytes or AttributeType.Json
            ? throw Invalid($"Property '{property.Name}' cannot be compared.")
            : property;

    /// <summary>A literal as the type of its property. Only text keeps its spaces.</summary>
    public static object Value(Property property, string text)
    {
        var trimmed = text.Trim(White);
        return property.Type switch
        {
            AttributeType.Text => text,
            AttributeType.Boolean => trimmed switch
            {
                "true" or "1" => true,
                "false" or "0" => false,
                _ => throw NoValue(property, text, "true, false, 1 or 0"),
            },
            AttributeType.Int32 or AttributeType.Int64 => Integer(trimmed)
                ?? throw NoValue(property, text, "a whole number within 64 bits or a fraction that a double keeps"),
            AttributeType.Decimal or AttributeType.Double => InDoubleRange(trimmed)
                ? trimmed
                : throw NoValue(property, text, "a number within the range of a double"),
            _ => trimmed,
        };
    }

    /// <summary>The pattern of PropertyIsLike with %, _ and \ of SQL; the characters of the client are data.</summary>
    public static string Pattern(string text, string? wildCard, string? singleChar, string? escapeChar)
    {
        if (
            (wildCard, singleChar, escapeChar) is not ([var wild], [var single], [var escape])
            || wild == single
            || wild == escape
            || single == escape
        )
        {
            throw Invalid(
                "PropertyIsLike in FILTER needs wildCard, singleChar and escapeChar: one character each, all different."
            );
        }
        var pattern = new StringBuilder(text.Length + 8);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == escape)
            {
                if (++i == text.Length)
                {
                    throw Invalid(
                        "The pattern of PropertyIsLike in FILTER ends with its escapeChar. Escape it or remove it."
                    );
                }
                Data(pattern, text[i]);
            }
            else if (text[i] == wild)
            {
                pattern.Append('%');
            }
            else if (text[i] == single)
            {
                pattern.Append('_');
            }
            else
            {
                Data(pattern, text[i]);
            }
        }
        return pattern.ToString();
    }

    /// <summary>Text compared without case: a pattern in which every character is data.</summary>
    public static string Escaped(string text)
    {
        var pattern = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            Data(pattern, c);
        }
        return pattern.ToString();
    }

    /// <summary>In an Or, all Equal tests on one column become one AnyOf at the place of the first.</summary>
    public static ImmutableArray<RowFilter> Lists(List<RowFilter> items)
    {
        var values = new Dictionary<string, List<object>>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item is Compare { Operator: CompareOperator.Equal } equal)
            {
                if (!values.TryGetValue(equal.Column, out var list))
                {
                    values[equal.Column] = list = [];
                }
                list.Add(equal.Value);
            }
        }
        var result = ImmutableArray.CreateBuilder<RowFilter>(items.Count);
        foreach (var item in items)
        {
            if (item is not Compare { Operator: CompareOperator.Equal } equal)
            {
                result.Add(item);
            }
            else if (values.Remove(equal.Column, out var list))
            {
                result.Add(list.Count == 1 ? equal : new AnyOf(equal.Column, [.. list]));
            }
        }
        return result.ToImmutable();
    }

    /// <summary>
    /// The box of an Envelope, east first. Without srsName it counts in the CRS of the table in the order of EPSG, but
    /// only if SRSNAME is missing or names that CRS in that order.
    /// </summary>
    public static PlacedBox Box(
        FeatureType type,
        AnswerCrs? requested,
        IProjection projection,
        string? srsName,
        string lower,
        string upper
    )
    {
        AnswerCrs crs;
        if (srsName is null)
        {
            crs = CrsNames.Default(type);
            if (requested is { } asked && (asked.Crs.Id != crs.Crs.Id || asked.NorthFirst != crs.NorthFirst))
            {
                // WFS 2.0 (OGC 09-025r2, 7.9.2.5.3.4) reads a geometry without a CRS in the default CRS of the type.
                // SRSNAME alone in the WFS: address does not help ogr2ogr: GDAL then labels its degrees with that CRS.
                throw Invalid(
                    $"The Envelope in FILTER has no srsName. WFS 2.0 reads it in the CRS of layer {type.Definition.Name}, {crs.Name}, but SRSNAME names {RequestText.Quote(asked.Name)}, so it is not clear which CRS the numbers are in. Write srsName in the Envelope. For ogr2ogr with -spat and -t_srs, put SRSNAME with the same CRS as -t_srs into the WFS: address, or reproject in a second step."
                );
            }
        }
        else
        {
            crs = CrsNames.Find(type, srsName, projection)
                ?? throw Invalid(
                    $"The Envelope in FILTER names the CRS {RequestText.Quote(srsName)}, which layer {type.Definition.Name} does not offer. Use one of {string.Join(", ", CrsNames.Offered(type))}."
                );
        }
        var (x1, y1) = Point(lower);
        var (x2, y2) = Point(upper);
        if (crs.NorthFirst)
        {
            (x1, y1, x2, y2) = (y1, x1, y2, x2);
        }
        return x1 <= x2 && y1 <= y2
            ? new PlacedBox(crs.Crs, new Box(x1, y1, x2, y2))
            : throw Invalid(
                "The Envelope in FILTER has a lowerCorner above its upperCorner. Write the minimum first, also across 180 degrees."
            );
    }

    public static WfsException Parsing(string message) => new(WfsException.OperationParsingFailed, "filter", message);

    public static WfsException Invalid(string message) => new(WfsException.InvalidParameterValue, "filter", message);

    public static WfsException NotSupported(string message) => new(WfsException.OptionNotSupported, "filter", message);

    private static (double, double) Point(string text)
    {
        var parts = text.Split(White, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 && Finite(parts[0]) is { } x && Finite(parts[1]) is { } y
            ? (x, y)
            : throw Invalid("A corner of the Envelope in FILTER needs two finite numbers, such as 28.9 40.9.");
    }

    private static double? Finite(string text) =>
        IsNumber(text)
        && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && double.IsFinite(value)
            ? value
            : null;

    /// <summary>Digits with one point at most and an exponent, ASCII only: no NaN, no infinity, no group marks.</summary>
    private static bool IsNumber(ReadOnlySpan<char> text)
    {
        var i = text is ['+' or '-', ..] ? 1 : 0;
        var (digits, point) = (0, false);
        for (; i < text.Length && (char.IsAsciiDigit(text[i]) || (text[i] == '.' && !point)); i++)
        {
            (digits, point) = (digits + (text[i] == '.' ? 0 : 1), point || text[i] == '.');
        }
        if (digits == 0)
        {
            return false;
        }
        if (i < text.Length && text[i] is 'e' or 'E')
        {
            i += i + 1 < text.Length && text[i + 1] is '+' or '-' ? 2 : 1;
            var start = i;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
            {
                i++;
            }
            return i > start && i == text.Length;
        }
        return i == text.Length;
    }

    /// <summary>
    /// A literal for an integer column, exactly: a long for every whole number within 64 bits, also with a point or
    /// an exponent; a double for a real fraction, if the double still has a fraction. Null for anything else: a
    /// double that lost the fraction would find the whole number beside it, and one beyond 64 bits would equal the
    /// largest bigint once PostgreSQL turns the column into a double.
    /// </summary>
    private static object? Integer(string text)
    {
        if (!Scientific(text, out var negative, out var digits, out var exponent))
        {
            return null;
        }
        if (digits.Length == 0)
        {
            return 0L;
        }
        if (exponent >= 0)
        {
            var whole =
                (negative ? "-" : "") + digits + new string('0', digits.Length + exponent <= 19 ? (int)exponent : 0);
            return
                digits.Length + exponent <= 19
                && long.TryParse(whole, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
                ? value
                : null;
        }
        var fraction = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        return double.IsFinite(fraction) && fraction != Math.Floor(fraction) ? fraction : null;
    }

    /// <summary>A number that a double holds without turning it into infinity, or into zero when it is not zero.</summary>
    private static bool InDoubleRange(string text) =>
        Scientific(text, out _, out var digits, out _)
        && double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture) is var value
        && double.IsFinite(value)
        && (value != 0 || digits.Length == 0);

    /// <summary>
    /// The written number as digits times a power of ten: the digits without zeros in front or at the end, empty for
    /// zero. The exponent stops at a million either way, which is beyond every double and every long.
    /// </summary>
    private static bool Scientific(string text, out bool negative, out string digits, out long exponent)
    {
        (negative, digits, exponent) = (false, "", 0);
        if (!IsNumber(text))
        {
            return false;
        }
        var mark = text.IndexOfAny(['e', 'E']);
        var number = mark < 0 ? text : text[..mark];
        if (mark >= 0)
        {
            var power = text.AsSpan(mark + 1).TrimStart('+');
            var sign = power is ['-', ..] ? -1 : 1;
            foreach (var c in power.TrimStart('-'))
            {
                exponent = Math.Min(exponent * 10 + (c - '0'), 1_000_000);
            }
            exponent *= sign;
        }
        negative = number is ['-', ..];
        var point = number.IndexOf('.', StringComparison.Ordinal);
        if (point >= 0)
        {
            exponent -= number.Length - point - 1;
            number = number.Remove(point, 1);
        }
        var all = number.TrimStart('+', '-').TrimStart('0');
        digits = all.TrimEnd('0');
        exponent += all.Length - digits.Length;
        return true;
    }

    private static WfsException NoValue(Property property, string text, string expected) =>
        Invalid($"FILTER compares property '{property.Name}' with {RequestText.Quote(text)}, which is not {expected}.");

    private static void Data(StringBuilder pattern, char c)
    {
        if (c is '%' or '_' or '\\')
        {
            pattern.Append('\\');
        }
        pattern.Append(c);
    }
}
