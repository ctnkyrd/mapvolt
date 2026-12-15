using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>What the bytes of the maps share are booked for. A finished picture counts until it is sent.</summary>
internal enum BookingKind
{
    Pictures,
    Rows,
    PolygonFills,
}

/// <summary>Counts maps and pages refused as busy by cause, and booked bytes by kind. One per server.</summary>
public sealed class ServerLoad
{
    private readonly Lock _lock = new();
    private readonly long[] _booked = new long[3];
    private SortedDictionary<string, long> _refused = new(StringComparer.Ordinal);
    private string _bookedThen = ""; // at the last refusal
    private SortedDictionary<string, long> _refusedPages = new(StringComparer.Ordinal);
    private long _heldThen; // by pages, at the last refusal of a page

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

    /// <summary>Called once for each page or count of features that failed. Only "busy" has a cause.</summary>
    internal void CountPage(MapvoltException error, long heldByPages)
    {
        if (error.Data["cause"] is string cause)
        {
            lock (_lock)
            {
                _refusedPages[cause] = _refusedPages.GetValueOrDefault(cause) + 1;
                _heldThen = heldByPages;
            }
        }
    }

    /// <summary>The refusals since the last call in one line: maps first, then pages. Null: there was none.</summary>
    public string? TakeReport()
    {
        lock (_lock)
        {
            (var maps, _refused) = (_refused, new(StringComparer.Ordinal));
            (var pages, _refusedPages) = (_refusedPages, new(StringComparer.Ordinal));
            var sentences = new List<string>(2);
            if (maps.Count > 0)
            {
                sentences.Add($"{Refused(maps, "maps")} Booked at the last one: {_bookedThen}.");
            }
            if (pages.Count > 0)
            {
                sentences.Add($"{Refused(pages, "pages")} Held by pages at the last one: {_heldThen / 1_000_000} MB.");
            }
            return sentences.Count == 0 ? null : string.Join(' ', sentences);
        }
    }

    private static string Refused(SortedDictionary<string, long> causes, string what) =>
        $"{causes.Values.Sum()} {what} refused as busy: {string.Join(", ", causes.Select(entry => $"{entry.Key} {entry.Value}"))}.";
}
