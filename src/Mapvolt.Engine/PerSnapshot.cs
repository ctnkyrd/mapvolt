using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>
/// One value for the active snapshot, built at its first use and shared by all requests, also by those that come while
/// it is built. An exception of the factory goes to the caller and is not kept. With the next snapshot the old value is
/// let go.
/// </summary>
/// <remarks>
/// The snapshot is the key by reference, not its revision: the revision stays the same when a layer is lost or comes
/// back. Only the last value is kept. A request that still holds an older snapshot gets a value that fits it, and the
/// next request for the active one builds again.
/// </remarks>
/// <param name="create">Builds the value. Runs under a lock, so it must not wait for another request.</param>
public sealed class PerSnapshot<T>(Func<Snapshot, T> create)
    where T : class
{
    private readonly Lock _lock = new();
    private volatile Entry? _last;

    public T Get(Snapshot snapshot)
    {
        if (_last is { } known && ReferenceEquals(known.Snapshot, snapshot))
        {
            return known.Value;
        }
        lock (_lock)
        {
            // Another caller may have built it while this one waited.
            if (_last is { } built && ReferenceEquals(built.Snapshot, snapshot))
            {
                return built.Value;
            }
            var value = create(snapshot);
            _last = new Entry(snapshot, value);
            return value;
        }
    }

    private sealed class Entry(Snapshot snapshot, T value)
    {
        public Snapshot Snapshot { get; } = snapshot;
        public T Value { get; } = value;
    }
}
