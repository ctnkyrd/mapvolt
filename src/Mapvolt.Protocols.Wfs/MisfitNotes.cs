using System.Collections.Concurrent;

namespace Mapvolt.Protocols.Wfs;

/// <summary>
/// Counts, for one configuration, the pages that held values that did not have the form of their column's type. A
/// request adds its pages when it is done, so pages that end at the same time are each counted once.
/// </summary>
internal sealed class MisfitNotes
{
    private readonly ConcurrentDictionary<(string Layer, string Column), (long Pages, long Values)> _counts = new();

    /// <summary>
    /// Adds one page with <paramref name="values"/> such values. IsDue: this page is the 1st, 10th, 100th and so on,
    /// the one to report.
    /// </summary>
    public (long Pages, long Values, bool IsDue) Add(string layer, string column, int values)
    {
        var (pages, total) = _counts.AddOrUpdate(
            (layer, column),
            static (_, added) => (1, added),
            static (_, known, added) => (known.Pages + 1, known.Values + added),
            values
        );
        return (pages, total, IsPowerOfTen(pages));
    }

    private static bool IsPowerOfTen(long number)
    {
        while (number >= 10 && number % 10 == 0)
        {
            number /= 10;
        }
        return number == 1;
    }
}
