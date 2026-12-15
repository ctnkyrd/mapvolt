using System.Globalization;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tables;
using NpgsqlTypes;

namespace Mapvolt.Sources.PostGis.Queries;

/// <summary>
/// Conditions as SQL. The column decides the type of a value: <c>real = 0.1</c> is never true when 0.1 is sent as
/// a double. A value that does not fit the column is an error, because a condition that is never true would only
/// show as a map with something missing.
/// </summary>
internal static class FilterSql
{
    private const int DeepestFilter = 32;
    private static readonly DateOnly _firstDay = new(2000, 1, 1);

    public static void Append(SqlText sql, RowFilter filter, TableInfo table, int depth = 0)
    {
        if (depth > DeepestFilter)
        {
            throw Wrong($"a condition is nested deeper than {DeepestFilter} levels");
        }

        switch (filter)
        {
            case AllOf { Items: { IsDefaultOrEmpty: false } items }:
                for (var i = 0; i < items.Length; i++)
                {
                    sql.Add(i == 0 ? "(" : " AND ");
                    Append(sql, items[i], table, depth + 1);
                }

                sql.Add(")");
                break;
            case AllOf:
                sql.Add("true");
                break;
            case Compare compare:
                AppendCompare(sql, compare, Column(table, compare.Column));
                break;
            case AnyOf { Values.IsDefaultOrEmpty: true } any:
                Column(table, any.Column);
                sql.Add("false");
                break;
            case AnyOf any:
                AppendAnyOf(sql, any, Column(table, any.Column));
                break;
            case IsNull isNull:
                sql.Add(SqlName.Quote(AnyColumn(table, isNull.Column).Name)).Add(" IS NULL");
                break;
            default:
                throw Wrong("this kind of condition is not supported by PostGIS sources");
        }
    }

    private static void AppendCompare(SqlText sql, Compare compare, ColumnInfo column)
    {
        var range = compare.Operator is not (CompareOperator.Equal or CompareOperator.NotEqual);
        if (range && column.Class is (ColumnClass.Boolean or ColumnClass.TextByCast or ColumnClass.Uuid))
        {
            throw Wrong(
                $"column {column.Name} ({column.TypeName}) has no order, so only eq, ne and a list are possible"
            );
        }

        var (type, values) = Convert(column, [compare.Value]);
        sql.Add(Left(column))
            .Add(
                compare.Operator switch
                {
                    CompareOperator.Equal => " = ",
                    CompareOperator.NotEqual => " <> ",
                    CompareOperator.Greater => " > ",
                    CompareOperator.GreaterOrEqual => " >= ",
                    CompareOperator.Less => " < ",
                    CompareOperator.LessOrEqual => " <= ",
                    _ => throw Wrong("the comparison is unknown"),
                }
            )
            .Value(values.GetValue(0)!, type);
    }

    private static void AppendAnyOf(SqlText sql, AnyOf any, ColumnInfo column)
    {
        var (type, values) = Convert(column, [.. any.Values]);
        sql.Add(Left(column)).Add(" = ANY (").Value(values, NpgsqlDbType.Array | type).Add(")");
    }

    private static string Left(ColumnInfo column) =>
        SqlName.Quote(column.Name) + (column.Class == ColumnClass.TextByCast ? "::text" : "");

    private static ColumnInfo Column(TableInfo table, string name)
    {
        var column = AnyColumn(table, name);
        return column.Class is ColumnClass.Other or ColumnClass.Geometry or ColumnClass.Geography
            ? throw Wrong($"column {name} has the type {column.TypeName}, which cannot be compared. Use a view")
            : column;
    }

    private static ColumnInfo AnyColumn(TableInfo table, string name) =>
        table.Find(name)
        ?? throw Wrong(
            $"table {table.Schema}.{table.Name} has no column {name}. Check the spelling; capital letters count"
        );

    /// <summary>One array for all values, so that a list has a single type.</summary>
    private static (NpgsqlDbType Type, Array Values) Convert(ColumnInfo column, object[] values)
    {
        switch (column.Class)
        {
            case ColumnClass.Integer when values.Any(v => v is double d && !IsWhole(d)):
                return (NpgsqlDbType.Double, All(column, values, ToDouble));
            case ColumnClass.Integer:
                return (NpgsqlDbType.Bigint, All(column, values, ToInteger));
            case ColumnClass.Real:
                return (NpgsqlDbType.Real, All<float>(column, values, v => ToDouble(v) is { } d ? (float)d : null));
            case ColumnClass.Double:
                return (NpgsqlDbType.Double, All(column, values, ToDouble));
            case ColumnClass.Decimal when values.Any(v => v is double && ToDecimal(v) is null):
                return (NpgsqlDbType.Double, All(column, values, ToDouble)); // larger than a decimal can be
            case ColumnClass.Decimal:
                return (NpgsqlDbType.Numeric, All(column, values, ToDecimal));
            case ColumnClass.Boolean:
                return (NpgsqlDbType.Boolean, All<bool>(column, values, v => v as bool?));
            case ColumnClass.Text or ColumnClass.TextByCast:
                return (NpgsqlDbType.Text, Array.ConvertAll(values, v => ToText(column, v)));
            // Dates and times go as the numbers that PostgreSQL keeps, counted from 2000-01-01. The driver would send
            // the first and the last value of .NET as -infinity and infinity.
            case ColumnClass.Date:
                return (
                    NpgsqlDbType.Date,
                    All<int>(column, values, v =>
                        DateOnly.TryParseExact(
                            v as string,
                            "yyyy-MM-dd",
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.None,
                            out var date
                        )
                            ? date.DayNumber - _firstDay.DayNumber
                            : null
                    )
                );
            case ColumnClass.Time:
                return (
                    NpgsqlDbType.Time,
                    All<TimeOnly>(column, values, v =>
                        TimeOnly.TryParse(v as string, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                            ? time
                            : null
                    )
                );
            case ColumnClass.Timestamp:
                return (NpgsqlDbType.Timestamp, All(column, values, v => ToTime(v, zoned: false)));
            case ColumnClass.TimestampWithZone:
                return (NpgsqlDbType.TimestampTz, All(column, values, v => ToTime(v, zoned: true)));
            case ColumnClass.Uuid:
                return (
                    NpgsqlDbType.Uuid,
                    All<Guid>(column, values, v => Guid.TryParse(v as string, out var id) ? id : null)
                );
            default:
                throw Wrong($"column {column.Name} has the type {column.TypeName}, which cannot be compared");
        }
    }

    private static T[] All<T>(ColumnInfo column, object[] values, Func<object, T?> convert)
        where T : struct => Array.ConvertAll(values, v => convert(v) ?? throw DoesNotFit(column, v));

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

    /// <summary>A double becomes the shortest decimal that names it: 0.1 is 0.1 and not 0.1000000000000000055.</summary>
    private static decimal? ToDecimal(object value) =>
        value switch
        {
            long whole => whole,
            int whole => whole,
            double number => Parse(number.ToString("R", CultureInfo.InvariantCulture)),
            string text => Parse(text),
            _ => null,
        };

    private static decimal? Parse(string text) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>
    /// Microseconds since 2000-01-01. Without a zone a value counts as UTC against a column with a zone, and as written
    /// against one without. A seventh digit is rounded half to even, as PostgreSQL does with the same text.
    /// </summary>
    private static long? ToTime(object value, bool zoned)
    {
        if (
            !DateTimeOffset.TryParse(
                value as string,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var time
            )
        )
        {
            return null;
        }

        var ticks = (zoned ? time.UtcTicks : time.Ticks) - _firstDay.ToDateTime(TimeOnly.MinValue).Ticks;
        var micros = Math.DivRem(ticks, TimeSpan.TicksPerMicrosecond, out var rest);
        if (rest < 0)
        {
            (micros, rest) = (micros - 1, rest + TimeSpan.TicksPerMicrosecond);
        }

        return rest > 5 || (rest == 5 && micros % 2 != 0) ? micros + 1 : micros;
    }

    /// <summary>PostgreSQL holds no U+0000, and half of a UTF-16 pair is no letter at all.</summary>
    private static string ToText(ColumnInfo column, object value) =>
        value is not string text ? throw DoesNotFit(column, value)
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

    private static MapvoltException DoesNotFit(ColumnInfo column, object value)
    {
        var text = System.Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        var cut = text.Length > 40 && char.IsHighSurrogate(text[39]) ? 39 : 40;
        // The message goes into XML, which cannot carry control characters or a broken pair.
        var shown =
            !IsText(text) || text.Any(char.IsControl) ? "given"
            : text.Length <= 40 ? text
            : string.Concat(text.AsSpan(0, cut), "...");
        var hint =
            column.Class is ColumnClass.Text or ColumnClass.TextByCast ? ". Write the value in quotes"
            : column.Class == ColumnClass.Date ? ". Write it as 2026-12-31"
            : "";
        return Wrong(
            $"the value {shown} does not fit column {column.Name}, which has the type {column.TypeName}{hint}"
        );
    }

    private static MapvoltException Wrong(string text) =>
        new(ErrorKind.InvalidParameter, $"A condition is not valid: {text}.");
}
