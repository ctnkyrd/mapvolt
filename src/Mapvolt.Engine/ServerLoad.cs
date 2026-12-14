using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>What the bytes of the maps share are booked for. A finished picture counts until it is sent.</summary>
internal enum BookingKind
{
    Pictures,
    Rows,
    PolygonFills,
}

/// <summary>Counts maps refused as busy by cause, and booked bytes by kind. One per server.</summary>
public sealed class ServerLoad
{
    private readonly Lock _lock = new();
    private readonly long[] _booked = new long[3];
    private SortedDictionary<string, long> _refused = new(StringComparer.Ordinal);
    private string _bookedThen = ""; // at the last refusal

    internal long Booked(BookingKind kind) => Interlocked.Read(ref _booked[(int)kind]);

    internal void Book(BookingKind kind, long bytes) => Interlocked.Add(ref _booked[(int)kind], bytes);

    /// <summary>Called once for each map that failed. Only "busy" has a cause.</summary>
    internal void Count(MapvoltException error)
    {
        if (error.Data["cause"] is string cause)
        {
            lock (_lock)
            {
                _refused[cause] = _refused.GetValueOrDefault(cause) + 1;
                var kinds = Enum.GetValues<BookingKind>().Select(kind => $"{kind} {Booked(kind) / 1_000_000} MB");
                _bookedThen = string.Join(", ", kinds);
            }
        }
    }

    /// <summary>The refusals since the last call in one line. Null: there was none.</summary>
    public string? TakeReport()
    {
        lock (_lock)
        {
            (var refused, _refused) = (_refused, new(StringComparer.Ordinal));
            var causes = string.Join(", ", refused.Select(entry => $"{entry.Key} {entry.Value}"));
            return refused.Count == 0
                ? null
                : $"{refused.Values.Sum()} maps refused as busy: {causes}. Booked at the last one: {_bookedThen}.";
        }
    }
}
