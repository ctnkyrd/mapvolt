using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>
/// One value for the active snapshot, built at its first use and shared by all requests, also by those that come while
/// it is built. An exception of the factory goes to the caller and is not kept. With the next snapshot the old value is
/// let go.
/// </summary>
/// <param name="create">Builds the value.</param>
public sealed class PerSnapshot<T>(Func<Snapshot, T> create)
    where T : class
{
    public T Get(Snapshot snapshot)
    {
        _ = create;
        throw new NotImplementedException("The tests come first.");
    }
}
