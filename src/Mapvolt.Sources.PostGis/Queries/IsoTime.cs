using System.Globalization;
using System.Text.RegularExpressions;

namespace Mapvolt.Sources.PostGis.Queries;

/// <summary>
/// A date or a time in one of the ISO 8601 forms that clients write, read the same way for requests and for the filters
/// of a layer. Nothing is guessed: 01/02/2026 could be the first of February or the second of January.
/// </summary>
/// <param name="Day">Ticks of the time of day, or null if only a date was written.</param>
/// <param name="Offset">Minutes east of UTC, or null if no zone was written.</param>
internal readonly partial record struct IsoTime(DateOnly Date, long? Day, int? Offset)
{
    private static readonly long _epoch = new DateTime(2000, 1, 1).Ticks;

    /// <summary>2026-12-31, then perhaps T or a space and a time, then perhaps Z or an offset after the time.</summary>
    public static IsoTime? Read(string? text)
    {
        if (text is null || DateForm().Match(text) is not { Success: true } match)
        {
            return null;
        }

        if (
            !DateOnly.TryParseExact(
                match.Groups["date"].Value,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date
            )
        )
        {
            return null;
        }

        long? day = null;
        if (match.Groups["time"].Success)
        {
            day = ReadDay(match.Groups["time"].Value);
            if (day is null)
            {
                return null;
            }
        }

        int? offset = null;
        if (match.Groups["zone"].Success)
        {
            var zone = match.Groups["zone"].Value;
            if (zone != "Z")
            {
                var hours = int.Parse(zone.AsSpan(1, 2), CultureInfo.InvariantCulture);
                var minutes = int.Parse(zone.AsSpan(4, 2), CultureInfo.InvariantCulture);
                if (hours > 15 || minutes > 59)
                {
                    return null;
                }

                offset = (zone[0] == '-' ? -1 : 1) * ((hours * 60) + minutes);
            }
            else
            {
                offset = 0;
            }
        }

        return new IsoTime(date, day, offset);
    }

    /// <summary>Ticks of HH:mm, HH:mm:ss or HH:mm:ss with up to 7 decimals. Null for anything else.</summary>
    public static long? ReadDay(string? text)
    {
        if (text is null || DayForm().Match(text) is not { Success: true } match)
        {
            return null;
        }

        var hours = int.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture);
        var minutes = int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture);
        var seconds = match.Groups["s"].Success ? int.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture) : 0;
        if (hours > 23 || minutes > 59 || seconds > 59)
        {
            return null;
        }

        var fraction = match.Groups["f"].Success
            ? long.Parse(match.Groups["f"].Value.PadRight(7, '0'), CultureInfo.InvariantCulture)
            : 0;
        return (((((hours * 60L) + minutes) * 60) + seconds) * TimeSpan.TicksPerSecond) + fraction;
    }

    /// <summary>
    /// Microseconds since 2000-01-01, as PostgreSQL keeps a timestamp. A seventh decimal is rounded half to even, as
    /// PostgreSQL rounds the same text. Without a zone the time counts as written, which is UTC for a column with a zone.
    /// Null beyond the years 1 to 9999, also when a zone moves the time over the edge.
    /// </summary>
    public long? Microseconds()
    {
        var ticks = Date.ToDateTime(TimeOnly.MinValue).Ticks + (Day ?? 0) - ((Offset ?? 0) * TimeSpan.TicksPerMinute);
        return ticks < 0 || ticks > DateTime.MaxValue.Ticks ? null : RoundToMicroseconds(ticks - _epoch);
    }

    /// <summary>Half to even, also for negative numbers.</summary>
    public static long RoundToMicroseconds(long ticks)
    {
        var micros = Math.DivRem(ticks, TimeSpan.TicksPerMicrosecond, out var rest);
        if (rest < 0)
        {
            (micros, rest) = (micros - 1, rest + TimeSpan.TicksPerMicrosecond);
        }

        return rest > 5 || (rest == 5 && micros % 2 != 0) ? micros + 1 : micros;
    }

    [GeneratedRegex(
        @"^(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2})(?:[T ](?<time>[0-9:.]+)(?<zone>Z|[+-][0-9]{2}:[0-9]{2})?)?$",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex DateForm();

    [GeneratedRegex(
        @"^(?<h>[0-9]{2}):(?<m>[0-9]{2})(?::(?<s>[0-9]{2})(?:\.(?<f>[0-9]{1,7}))?)?$",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex DayForm();
}
