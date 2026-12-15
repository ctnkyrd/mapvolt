namespace Mapvolt.Config;

/// <summary>A place in the document, counted from 1.</summary>
internal readonly record struct Position(int Line, int Column);

/// <summary>Collects the errors of one run. Sorted by position when read.</summary>
internal sealed class ErrorList
{
    // A document with thousands of mistakes is not helped by thousands of lines.
    public const int Limit = 100;

    private readonly List<ConfigurationError> _items = [];
    private bool _truncated;

    public int Count => _items.Count;

    /// <summary>No error is kept any more: more work for an error is wasted.</summary>
    public bool IsFull => _items.Count >= Limit;

    public void Add(Position at, string path, string message)
    {
        if (_items.Count >= Limit)
        {
            _truncated = true;
            return;
        }

        // The last guard: whatever built the text, no error holds a key.
        _items.Add(new ConfigurationError(at.Line, at.Column, KeyForm.Mask(path), KeyForm.Mask(message)));
    }

    public System.Collections.Immutable.ImmutableArray<ConfigurationError> ToSorted()
    {
        var sorted = _items.OrderBy(e => e.Line).ThenBy(e => e.Column).ToList(); // OrderBy is stable
        if (_truncated && sorted.Count > 0)
        {
            var last = sorted[^1];
            sorted.Add(
                new ConfigurationError(
                    last.Line,
                    last.Column,
                    "",
                    $"More than {Limit} errors were found and the rest is not listed. Fix these first, then check again."
                )
            );
        }

        return [.. sorted];
    }
}
