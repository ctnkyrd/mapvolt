using Mapvolt.Core;

namespace Mapvolt.Config;

/// <summary>
/// The contract of the projection wants a CPU slot also for a single box. The extents in Capabilities are
/// computed once per snapshot, outside a map, so this holds the state of the projection for the duration of
/// that work and releases it afterwards. It is used by one thread and takes no CPU permit.
/// </summary>
internal sealed class BorrowedSlot : ICpuSlot
{
    private readonly Dictionary<Type, IDisposable> _states = [];

    public T State<T>(Func<T> create)
        where T : class, IDisposable
    {
        if (_states.TryGetValue(typeof(T), out var known))
        {
            return (T)known;
        }
        var state = create();
        _states.Add(typeof(T), state);
        return state;
    }

    public void Dispose()
    {
        foreach (var state in _states.Values)
        {
            state.Dispose();
        }
        _states.Clear();
    }
}
