using System.Globalization;
using System.Text.Json;
using System.Text.Unicode;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>
/// The exact form of the text of each typed value. A writer puts a value into its page as its type only if the whole
/// text has that form, so that whoever writes rows cannot add members to a page or break a client. The forms are the
/// ones PostgreSQL gives, as ASCII. Each is a byte loop: <c>TryParse</c> and <c>Utf8Parser</c> accept spaces, signs
/// and prefixes, so they cannot tell a form from a value that has one.
/// </summary>
internal static class ValueForms
{
    /// <summary>Json deeper than this is text. The value stands 4 levels deep in a page, and .NET refuses more than 64.</summary>
    public const int MaxJsonDepth = 60;

    /// <summary>A numeric with more digits before the point makes Python 3.12 refuse the whole page.</summary>
    public const int MaxDecimalDigits = 4300;

    /// <summary>Only a backstop: the check of <see cref="MaxJsonDepth"/> ends the reading first.</summary>
    private const int ReaderDepth = 64;

    private const int Int32Digits = 10;
    private const int Int64Digits = 19;

    /// <summary>The words of PostgreSQL for numbers that are none: they are no value that does not fit.</summary>
    public static bool IsWord(ReadOnlySpan<byte> text) =>
        text.SequenceEqual("NaN"u8) || text.SequenceEqual("Infinity"u8) || text.SequenceEqual("-Infinity"u8);

    /// <summary>The PostgreSQL name of a type that is checked, for the operator's log.</summary>
    public static string NameOf(AttributeType type) =>
        type switch
        {
            AttributeType.Boolean => "boolean",
            AttributeType.Int32 => "integer",
            AttributeType.Int64 => "bigint",
            AttributeType.Decimal => "numeric",
            AttributeType.Double => "double precision",
            AttributeType.Date => "date",
            AttributeType.Time => "time",
            AttributeType.LocalDateTime => "timestamp",
            AttributeType.Instant => "timestamptz",
            AttributeType.Json => "json",
            _ => type.ToString(),
        };

    /// <summary>True: the text has the form of the type, or the type has no form to check (text, duration, bytes).</summary>
    public static bool Fits(AttributeType type, ReadOnlySpan<byte> text) =>
        type switch
        {
            AttributeType.Boolean => text.SequenceEqual("true"u8) || text.SequenceEqual("false"u8),
            AttributeType.Int32 => IsInteger(text, out var digits)
                && IsWithin(text, digits, Int32Digits, "2147483647"u8, "2147483648"u8),
            AttributeType.Int64 => IsInteger(text, out var digits)
                && IsWithin(text, digits, Int64Digits, "9223372036854775807"u8, "9223372036854775808"u8),
            AttributeType.Decimal => IsDecimal(text),
            AttributeType.Double => IsDouble(text),
            AttributeType.Date => DateLength(text) == text.Length,
            AttributeType.Time => IsTime(text),
            AttributeType.LocalDateTime => IsDateTime(text),
            AttributeType.Instant => text.EndsWith("Z"u8) && IsDateTime(text[..^1]),
            AttributeType.Json => IsJson(text),
            _ => true,
        };

    private static bool IsDigit(byte c) => c is >= (byte)'0' and <= (byte)'9';

    /// <summary>integer = ["-"] ("0" / %x31-39 *digit). The digits are those after the sign.</summary>
    private static bool IsInteger(ReadOnlySpan<byte> text, out ReadOnlySpan<byte> digits)
    {
        digits = text.StartsWith("-"u8) ? text[1..] : text;
        return !digits.IsEmpty
            && (
                digits.Length == 1
                    ? IsDigit(digits[0])
                    : digits[0] is >= (byte)'1' and <= (byte)'9'
                        && digits[1..].IndexOfAnyExceptInRange((byte)'0', (byte)'9') < 0
            );
    }

    /// <param name="text">With its sign.</param>
    /// <param name="digits">Without it.</param>
    /// <param name="width">The digits of the largest value.</param>
    private static bool IsWithin(
        ReadOnlySpan<byte> text,
        ReadOnlySpan<byte> digits,
        int width,
        ReadOnlySpan<byte> largest,
        ReadOnlySpan<byte> smallest
    ) =>
        digits.Length != width
            ? digits.Length < width
            : digits.SequenceCompareTo(text.StartsWith("-"u8) ? smallest : largest) <= 0;

    /// <summary>integer [frac], with at most <see cref="MaxDecimalDigits"/> digits before the point.</summary>
    private static bool IsDecimal(ReadOnlySpan<byte> text) => IsNumber(text, MaxDecimalDigits);

    /// <summary>integer [frac] [exp], and a finite value.</summary>
    private static bool IsDouble(ReadOnlySpan<byte> text)
    {
        var end = text.IndexOfAny((byte)'e', (byte)'E');
        return IsNumber(end < 0 ? text : text[..end], int.MaxValue)
            && (end < 0 || IsExponent(text[end..]))
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value);
    }

    /// <summary>integer [frac], with at most <paramref name="mostDigits"/> digits before the point.</summary>
    private static bool IsNumber(ReadOnlySpan<byte> text, int mostDigits)
    {
        var point = text.IndexOf((byte)'.');
        return IsInteger(point < 0 ? text : text[..point], out var digits)
            && digits.Length <= mostDigits
            && (point < 0 || IsFraction(text[point..]));
    }

    /// <summary>frac = "." 1*digit</summary>
    private static bool IsFraction(ReadOnlySpan<byte> text) =>
        text.Length > 1 && text[0] == '.' && text[1..].IndexOfAnyExceptInRange((byte)'0', (byte)'9') < 0;

    /// <summary>exp = ("e" / "E") ["+" / "-"] 1*digit</summary>
    private static bool IsExponent(ReadOnlySpan<byte> text)
    {
        var digits = text[1..];
        if (!digits.IsEmpty && digits[0] is (byte)'+' or (byte)'-')
        {
            digits = digits[1..];
        }
        return !digits.IsEmpty && digits.IndexOfAnyExceptInRange((byte)'0', (byte)'9') < 0;
    }

    /// <summary>date = 4*digit "-" 2digit "-" 2digit. The length of the date that the text begins with, or -1.</summary>
    private static int DateLength(ReadOnlySpan<byte> text)
    {
        var year = text.IndexOfAnyExceptInRange((byte)'0', (byte)'9');
        return
            year >= 4
            && text.Length >= year + 6
            && text[year] == '-'
            && IsTwoDigits(text[(year + 1)..])
            && text[year + 3] == '-'
            && IsTwoDigits(text[(year + 4)..])
            ? year + 6
            : -1;
    }

    private static bool IsTwoDigits(ReadOnlySpan<byte> text) => IsDigit(text[0]) && IsDigit(text[1]);

    /// <summary>time = 2digit ":" 2digit ":" 2digit ["." 1*6digit]</summary>
    private static bool IsTime(ReadOnlySpan<byte> text) =>
        text.Length >= 8
        && IsTwoDigits(text)
        && text[2] == ':'
        && IsTwoDigits(text[3..])
        && text[5] == ':'
        && IsTwoDigits(text[6..])
        && (
            text.Length == 8
            || (
                text[8] == '.'
                && text.Length is > 9 and <= 15
                && text[9..].IndexOfAnyExceptInRange((byte)'0', (byte)'9') < 0
            )
        );

    /// <summary>date "T" time</summary>
    private static bool IsDateTime(ReadOnlySpan<byte> text) =>
        DateLength(text) is var date and >= 0 && text.Length > date && text[date] == 'T' && IsTime(text[(date + 1)..]);

    /// <summary>
    /// One JSON value of valid UTF-8 and at most <see cref="MaxJsonDepth"/> levels, with nothing else but white space
    /// around it, and no number of more than <see cref="MaxDecimalDigits"/> digits before the point. The reader stops at
    /// the first level that is too deep, so no exception and no object come of it.
    /// </summary>
    private static bool IsJson(ReadOnlySpan<byte> text)
    {
        if (text.IsEmpty || !Utf8.IsValid(text))
        {
            return false;
        }
        var reader = new Utf8JsonReader(text, new JsonReaderOptions { MaxDepth = ReaderDepth });
        try
        {
            while (reader.Read())
            {
                if (
                    reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray
                    && reader.CurrentDepth >= MaxJsonDepth
                )
                {
                    return false;
                }
                if (reader.TokenType == JsonTokenType.Number && DigitsBeforePoint(reader.ValueSpan) > MaxDecimalDigits)
                {
                    return false;
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }
        return reader.BytesConsumed == text.Length;
    }

    /// <summary>The digits of a JSON number before its point or exponent, without its sign.</summary>
    private static int DigitsBeforePoint(ReadOnlySpan<byte> number)
    {
        var start = number.Length > 0 && number[0] == (byte)'-' ? 1 : 0;
        var end = number[start..].IndexOfAny((byte)'.', (byte)'e', (byte)'E');
        return end < 0 ? number.Length - start : end;
    }
}
