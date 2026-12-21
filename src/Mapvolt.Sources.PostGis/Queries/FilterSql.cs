using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tables;
using NpgsqlTypes;

namespace Mapvolt.Sources.PostGis.Queries;

/// <summary>
/// Conditions as SQL. The column decides the type of a value: <c>real = 0.1</c> is never true when 0.1 is sent as
/// a double. A value that does not fit the column is an error, because a condition that is never true would only
/// show as a map with something missing.
/// </summary>
/// <remarks>
/// Asked: the condition comes from a request. PostgreSQL may test it before the filter of the layer, so it must never
/// raise an error that depends on a row: a value that cannot be sent exactly is refused instead. A column that the
/// table does not have any more means that the table has changed.
/// </remarks>
internal static partial class FilterSql
{
    private const int DeepestFilter = 32;

    public static void Append(SqlText sql, RowFilter filter, TableInfo table, bool asked = false, int depth = 0)
    {
        if (depth > DeepestFilter)
        {
            throw Wrong($"a condition is nested deeper than {DeepestFilter} levels");
        }

        switch (filter)
        {
            case AllOf { Items: { IsDefaultOrEmpty: false } items }:
                AppendAll(sql, items, " AND ", table, asked, depth);
                break;
            case AllOf:
                sql.Add("true");
                break;
            case Or { Items: { IsDefaultOrEmpty: false } items }:
                AppendAll(sql, items, " OR ", table, asked, depth);
                break;
            case Or:
                sql.Add("false");
                break;
            case Not not:
                sql.Add("NOT (");
                Append(sql, not.Item, table, asked, depth + 1);
                sql.Add(")");
                break;
            case Compare compare:
                AppendCompare(sql, compare, Column(table, compare.Column, asked), asked);
                break;
            case AnyOf { Values.IsDefaultOrEmpty: true } any:
                Column(table, any.Column, asked);
                sql.Add("false");
                break;
            case AnyOf any:
                AppendAnyOf(sql, any, Column(table, any.Column, asked), asked);
                break;
            case IsNull isNull:
                sql.Add(SqlName.Quote(AnyColumn(table, isNull.Column, asked).Name)).Add(" IS NULL");
                break;
            case Like like:
                AppendLike(sql, like, AnyColumn(table, like.Column, asked), asked);
                break;
            case InBox inBox:
                MapQuery.AppendShapeInBox(sql, table, inBox.Box);
                break;
            default:
                throw Wrong("this kind of condition is not supported by PostGIS sources");
        }
    }

    /// <summary>A source that finds the table changed says so, whatever the condition, and names no schema.</summary>
    public static MapvoltException TableChanged(Exception? cause = null) =>
        new(
            ErrorKind.SourceUnavailable,
            "the table has changed since the configuration was loaded. Ask the operator to check it.",
            cause
        );

    private static void AppendAll(
        SqlText sql,
        ImmutableArray<RowFilter> items,
        string join,
        TableInfo table,
        bool asked,
        int depth
    )
    {
        for (var i = 0; i < items.Length; i++)
        {
            sql.Add(i == 0 ? "(" : join);
            Append(sql, items[i], table, asked, depth + 1);
        }

        sql.Add(")");
    }

    /// <summary>
    /// As text, also for char(n), citext, enums and uuid: without the cast char(5) never matches 'abc'. Never lower(),
    /// which knows nothing of the Turkish I.
    /// </summary>
    private static void AppendLike(SqlText sql, Like like, ColumnInfo column, bool asked)
    {
        if (column.Class is not (ColumnClass.Text or ColumnClass.TextByCast or ColumnClass.Uuid))
        {
            throw Wrong(
                $"column {column.Name}{TypeOf(column, asked)} is not text, and only text can be compared with Like"
            );
        }

        if (column.IsNondeterministic)
        {
            // PostgreSQL refuses it only when a row reaches the test, and that could be a hidden one.
            throw Wrong(
                $"column {column.Name} uses a nondeterministic collation, which PostgreSQL does not allow with LIKE. "
                    + "Compare it with equal instead"
            );
        }

        // An escape at the end raises an error in PostgreSQL, and only on a value that matches that far.
        var escapes = like.Pattern.Length - like.Pattern.TrimEnd('\\').Length;
        if (escapes % 2 == 1)
        {
            throw Wrong(
                $"the pattern for column {column.Name} ends with a single \\, which escapes nothing. Write \\\\ for the character"
            );
        }

        // ~~ and ~~* are LIKE and ILIKE, written with the schema of the operator.
        sql.Add(
                column.Class == ColumnClass.TextByCast
                    ? MapQuery.AsText(column)
                    : $"{SqlName.Quote(column.Name)}::pg_catalog.text"
            )
            .Add(like.MatchCase ? " OPERATOR(pg_catalog.~~) " : " OPERATOR(pg_catalog.~~*) ")
            .Value(ToText(column, like.Pattern, asked), NpgsqlDbType.Text);
    }

    private static void AppendCompare(SqlText sql, Compare compare, ColumnInfo column, bool asked)
    {
        var range = compare.Operator is not (CompareOperator.Equal or CompareOperator.NotEqual);
        if (range && column.Class is (ColumnClass.Boolean or ColumnClass.TextByCast or ColumnClass.Uuid))
        {
            throw Wrong(
                $"column {column.Name}{TypeOf(column, asked)} has no order, so it can only be equal or not equal, or one of a list"
            );
        }

        var (type, values) = Convert(column, [compare.Value], asked);
        sql.Add(Left(column))
            .Add(
                compare.Operator switch
                {
                    CompareOperator.Equal => " OPERATOR(pg_catalog.=) ",
                    CompareOperator.NotEqual => " OPERATOR(pg_catalog.<>) ",
                    CompareOperator.Greater => " OPERATOR(pg_catalog.>) ",
                    CompareOperator.GreaterOrEqual => " OPERATOR(pg_catalog.>=) ",
                    CompareOperator.Less => " OPERATOR(pg_catalog.<) ",
                    CompareOperator.LessOrEqual => " OPERATOR(pg_catalog.<=) ",
                    _ => throw Wrong("the comparison is unknown"),
                }
            )
            .Value(values.GetValue(0)!, type);
    }

    private static void AppendAnyOf(SqlText sql, AnyOf any, ColumnInfo column, bool asked)
    {
        var (type, values) = Convert(column, [.. any.Values], asked);
        sql.Add(Left(column)).Add(" OPERATOR(pg_catalog.=) ANY (").Value(values, NpgsqlDbType.Array | type).Add(")");
    }

    private static string Left(ColumnInfo column) =>
        column.Class == ColumnClass.TextByCast ? MapQuery.AsText(column) : SqlName.Quote(column.Name);

    private static ColumnInfo Column(TableInfo table, string name, bool asked)
    {
        var column = AnyColumn(table, name, asked);
        return column.Class is ColumnClass.Other or ColumnClass.Geometry or ColumnClass.Geography
            ? throw Wrong(
                asked
                    ? $"column {name} cannot be compared"
                    : $"column {name} has the type {column.TypeName}, which cannot be compared. Use a view"
            )
            : column;
    }

    /// <summary>A request names only columns that the inspection found, so one that is missing has gone since.</summary>
    private static ColumnInfo AnyColumn(TableInfo table, string name, bool asked) =>
        table.Find(name)
        ?? throw (
            asked
                ? TableChanged()
                : Wrong(
                    $"table {table.Schema}.{table.Name} has no column {name}. Check the spelling; capital letters count"
                )
        );

    /// <summary>One array for all values, so that a list has a single type.</summary>
    private static (NpgsqlDbType Type, Array Values) Convert(ColumnInfo column, object[] values, bool asked)
    {
        switch (column.Class)
        {
            case ColumnClass.Integer when values.Any(v => v is double d && !IsWhole(d)):
                return (NpgsqlDbType.Double, All(column, values, asked, ToDouble));
            case ColumnClass.Integer:
                return (NpgsqlDbType.Bigint, All(column, values, asked, ToInteger));
            case ColumnClass.Real:
                return (NpgsqlDbType.Real, All(column, values, asked, ToFloat));
            case ColumnClass.Double:
                return (NpgsqlDbType.Double, All(column, values, asked, ToDouble));
            // Never as a double: PostgreSQL would turn every row into a double, and a row with 1e400, which the filter
            // of the layer may hide, would raise an error. Apply keeps the numbers of the document within a decimal.
            case ColumnClass.Decimal:
                return (NpgsqlDbType.Numeric, All(column, values, asked, ToDecimal));
            case ColumnClass.Boolean:
                return (NpgsqlDbType.Boolean, All<bool>(column, values, asked, v => v as bool?));
            // As char(n) itself, whose spaces at the end count for nothing: as text, "AB " would differ from 'AB'.
            case ColumnClass.Text when column.TypeName == "bpchar":
                return (NpgsqlDbType.Char, Array.ConvertAll(values, v => ToText(column, v, asked)));
            case ColumnClass.Text or ColumnClass.TextByCast:
                return (NpgsqlDbType.Text, Array.ConvertAll(values, v => ToText(column, v, asked)));
            // Dates and times go as the numbers that PostgreSQL keeps, counted from 2000-01-01. The driver would send
            // the first and the last value of .NET as -infinity and infinity.
            // Dates and times go as the numbers that PostgreSQL keeps, counted from 2000-01-01. The driver would send
            // the first and the last value of .NET as -infinity and infinity.
            case ColumnClass.Date:
                return (NpgsqlDbType.Date, All(column, values, asked, ToDate));
            case ColumnClass.Time:
                return (NpgsqlDbType.Time, All(column, values, asked, ToDay));
            case ColumnClass.Timestamp:
                return (NpgsqlDbType.Timestamp, All(column, values, asked, v => ToTime(v, zoned: false)));
            case ColumnClass.TimestampWithZone:
                return (NpgsqlDbType.TimestampTz, All(column, values, asked, v => ToTime(v, zoned: true)));
            case ColumnClass.Uuid:
                return (
                    NpgsqlDbType.Uuid,
                    All<Guid>(column, values, asked, v => Guid.TryParse(v as string, out var id) ? id : null)
                );
            default:
                throw Wrong(
                    asked
                        ? $"column {column.Name} cannot be compared"
                        : $"column {column.Name} has the type {column.TypeName}, which cannot be compared"
                );
        }
    }

    private static T[] All<T>(ColumnInfo column, object[] values, bool asked, Func<object, T?> convert)
        where T : struct => Array.ConvertAll(values, v => convert(v) ?? throw DoesNotFit(column, v, asked));

    private static bool IsWhole(double value) => value == Math.Floor(value) && Math.Abs(value) < 9e18;

    private static long? ToInteger(object value) =>
        value switch
        {
            long whole => whole,
            int whole => whole,
            double number when IsWhole(number) => (long)number,
            string text
                when long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        };

    private static double? ToDouble(object value) =>
        value switch
        {
            double number => number,
            long whole => whole,
            int whole => whole,
            string text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        };

    /// <summary>A float that the value does not leave as infinity or 0 by itself.</summary>
    private static float? ToFloat(object value) =>
        ToDouble(value) is { } number
        && (float)number is var single
        && (double.IsFinite(number) == float.IsFinite(single))
        && (number == 0 || single != 0)
            ? single
            : null;

    /// <summary>
    /// The same number as a decimal, or null. A double becomes the shortest decimal that names it: 0.1 is 0.1 and not
    /// 0.1000000000000000055. A decimal has 28 digits, and would round more without a word: 1e-30 would be 0.
    /// </summary>
    private static decimal? ToDecimal(object value) =>
        value switch
        {
            long whole => whole,
            int whole => whole,
            double number => Exact(number.ToString("R", CultureInfo.InvariantCulture)),
            string text => Exact(text),
            _ => null,
        };

    private static decimal? Exact(string text) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
        && Digits(text) is { } wanted
        && Digits(number.ToString(CultureInfo.InvariantCulture)) == wanted
            ? number
            : null;

    /// <summary>The digits without zeros around them and the power of ten of the last one: 1.50e2 is (15, 1).</summary>
    private static (bool Negative, string Digits, int Power)? Digits(string text)
    {
        if (NumberForm().Match(text) is not { Success: true } match)
        {
            return null;
        }

        var fraction = match.Groups["f"].Value;
        var digits = (match.Groups["i"].Value + fraction).TrimStart('0');
        if (
            !int.TryParse(
                match.Groups["e"].Success ? match.Groups["e"].Value : "0",
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out var power
            )
        )
        {
            return null;
        }

        var trimmed = digits.TrimEnd('0');
        return trimmed.Length == 0
            ? (false, "", 0)
            : (match.Groups["s"].Value == "-", trimmed, power - fraction.Length + digits.Length - trimmed.Length);
    }

    private static int? ToDate(object value)
    {
        // GDAL writes every date with the time 00:00:00, so midnight without a zone is the date.
        if (IsoTime.Read(value as string) is not { Offset: null, Day: null or 0 } time)
        {
            return null;
        }

        return time.Date.DayNumber - new DateOnly(2000, 1, 1).DayNumber;
    }

    /// <summary>24:00:00 is refused: the time of a day ends before it.</summary>
    private static TimeSpan? ToDay(object value) =>
        IsoTime.ReadDay(value as string) is { } ticks
        && IsoTime.RoundToMicroseconds(ticks) is var micros and < TimeSpan.TicksPerDay / TimeSpan.TicksPerMicrosecond
            ? TimeSpan.FromTicks(micros * TimeSpan.TicksPerMicrosecond)
            : null;

    /// <summary>
    /// Without a zone a value counts as UTC against a column with a zone, and as written against one without. A zone
    /// against a column without one is refused: PostgreSQL would drop it without a word.
    /// </summary>
    private static long? ToTime(object value, bool zoned) =>
        IsoTime.Read(value as string) is { } time && (zoned || time.Offset is null) ? time.Microseconds() : null;

    /// <summary>PostgreSQL holds no U+0000, and half of a UTF-16 pair is no letter at all.</summary>
    private static string ToText(ColumnInfo column, object value, bool asked) =>
        value is not string text ? throw DoesNotFit(column, value, asked)
        : IsText(text) ? text
        : throw Wrong(
            $"a text for column {column.Name} contains U+0000 or half of a UTF-16 pair, which no text can hold"
        );

    private static bool IsText(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\0' || (char.IsSurrogate(text[i]) && !char.IsSurrogatePair(text, i++)))
            {
                return false;
            }
        }

        return true;
    }

    private static MapvoltException DoesNotFit(ColumnInfo column, object value, bool asked)
    {
        var hint = column.Class switch
        {
            ColumnClass.Text or ColumnClass.TextByCast => ". Write the value in quotes",
            ColumnClass.Date => ". Write it as 2026-12-31",
            ColumnClass.Timestamp => ". Write it as 2026-12-31T10:30:00, without a zone",
            ColumnClass.TimestampWithZone => ". Write it as 2026-12-31T10:30:00Z",
            ColumnClass.Time => ". Write it as 10:30:00",
            _ => "",
        };
        var type = asked ? "" : $", which has the type {column.TypeName}";
        return Wrong($"the value {Shown(value)} does not fit column {column.Name}{type}{hint}");
    }

    /// <summary>
    /// A client is told the column, never a type of the database: the name of an enum or a domain is the operator's,
    /// and _int4 is PostgreSQL's own. The operator is told, because it helps him.
    /// </summary>
    private static string TypeOf(ColumnInfo column, bool asked) => asked ? "" : $" ({column.TypeName})";

    /// <summary>The message goes into XML, which cannot carry control characters or a broken pair.</summary>
    private static string Shown(object value)
    {
        var text = System.Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        var cut = text.Length > 40 && char.IsHighSurrogate(text[39]) ? 39 : 40;
        return !IsText(text) || text.Any(char.IsControl) ? "given"
            : text.Length <= 40 ? text
            : string.Concat(text.AsSpan(0, cut), "...");
    }

    private static MapvoltException Wrong(string text) =>
        new(ErrorKind.InvalidParameter, $"A condition is not valid: {text}.");

    [GeneratedRegex(
        @"^(?<s>[+-]?)(?<i>[0-9]*)(?:\.(?<f>[0-9]*))?(?:[eE](?<e>[+-]?[0-9]+))?$",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex NumberForm();
}
