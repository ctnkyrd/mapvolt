using System.Collections.Concurrent;
using Mapvolt.Sources.PostGis.Tables;

namespace Mapvolt.Sources.PostGis;

/// <summary>
/// Stops a missing function from being reported as a changed table again and again. A 42883 names the layer as stale
/// so that the host inspects it. If that inspection finds the table as it was, the function is missing for all time,
/// and the same report would only repeat the inspection. This holds the description that was reported last, for each
/// table.
/// </summary>
internal sealed class StaleReads(TimeProvider? time = null)
{
    /// <summary>
    /// How long a report answers. After that a type that changed back and forth before the inspection is reported
    /// again, and a missing function costs one inspection in this time.
    /// </summary>
    internal static readonly TimeSpan Holds = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(string Table, string? Geometry), (TableInfo Table, long At)> _reported =
        new();

    /// <param name="key">The table and the geometry column of the layer.</param>
    /// <param name="current">The description of the table that the source holds now.</param>
    /// <returns>
    /// False if an inspection read the catalog since the last report, found the table unchanged, and the report is
    /// less than <see cref="Holds"/> old. The same reference means no inspection since, so it reports again.
    /// </returns>
    public bool MayReport((string Table, string? Geometry) key, TableInfo? current)
    {
        if (current is null)
        {
            return true;
        }

        var now = _time.GetTimestamp();
        if (
            _reported.TryGetValue(key, out var seen)
            && !ReferenceEquals(seen.Table, current)
            && _time.GetElapsedTime(seen.At, now) < Holds
            && seen.Table.SameDescription(current)
        )
        {
            return false;
        }

        _reported[key] = (current, now);
        return true;
    }

    /// <summary>A read that ended without error: a later 42883 is a new change, so the report is forgotten.</summary>
    public void Read((string Table, string? Geometry) key)
    {
        if (!_reported.IsEmpty)
        {
            _reported.TryRemove(key, out _);
        }
    }
}
