using System.Diagnostics;
using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>
/// The CPU slots of the server, and the permits of heavy requests: large maps and pages, and every count of features.
/// They hold a permit from before their first query to their end. There are half as many permits as slots, and a
/// request uses one slot at a time, so heavy requests never have more than half of the slots.
/// </summary>
public sealed class CpuSlots : IDisposable
{
    // [estimate] Enough for a burst of tiles; a longer queue could not be served within the 2 seconds.
    private const int QueuePerSlot = 32;

    private readonly Gate _gate;
    private readonly Gate _heavy;
    private readonly WaitEstimate _slotTime = new();
    private readonly WaitEstimate _heavyTime = new();
    private readonly Stack<SlotState> _idle = new();
    private bool _disposed;

    public CpuSlots()
        : this(Environment.ProcessorCount) { }

    public CpuSlots(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        Count = count;
        HeavyCount = Math.Max(1, count / 2);
        _gate = new Gate(count);
        _heavy = new Gate(HeavyCount);
    }

    public int Count { get; }

    public int HeavyCount { get; }

    public int InUse => (int)_gate.Used;

    public int HeavyInUse => (int)_heavy.Used;

    internal int Waiting => _gate.Waiting;

    /// <summary>
    /// The host calls <c>ThreadPool.SetMinThreads(slots.MinThreads, slots.MinThreads)</c> before it listens.
    /// Otherwise long native calls take the threads that Kestrel needs. Measured with 16 threads on 4 cores.
    /// </summary>
    public int MinThreads => Math.Max(16, 4 * Count);

    /// <summary>
    /// Waits for a slot. <paramref name="begins"/>: nothing of the request has been done yet, so it is refused at
    /// once if the queue is too long. A heavy map has no patience of its own; <paramref name="left"/> is the time
    /// until its deadline, and the queue is measured by it.
    /// </summary>
    /// <exception cref="MapvoltException">Busy</exception>
    internal async ValueTask<SlotRental> RentAsync(
        TimeSpan patience,
        bool begins,
        CancellationToken ct,
        TimeSpan? left = null
    )
    {
        if (begins)
        {
            var waiting = _gate.Waiting;
            if (waiting >= (long)QueuePerSlot * Count || _slotTime.IsTooLong(waiting, Count, left ?? patience))
            {
                throw Texts.Busy("slot queue");
            }
        }
        if (!await _gate.TakeAsync(1, patience, ct).ConfigureAwait(false))
        {
            throw Texts.Busy("slot wait");
        }
        SlotState? state;
        lock (_idle)
        {
            // The slot used last has warm caches. A slot without state costs nothing until it is used.
            state = _idle.TryPop(out var known) ? known : new SlotState();
        }
        return new SlotRental(this, state);
    }

    /// <exception cref="MapvoltException">Busy</exception>
    internal async ValueTask<HeavyPermit> EnterHeavyAsync(TimeSpan patience, CancellationToken ct)
    {
        if (
            _heavyTime.IsTooLong(_heavy.Waiting, HeavyCount, patience)
            || !await _heavy.TakeAsync(1, patience, ct).ConfigureAwait(false)
        )
        {
            throw Texts.Busy("heavy permit");
        }
        return new HeavyPermit(this);
    }

    internal HeavyPermit? TryEnterHeavy() => _heavy.TryTake(1) ? new HeavyPermit(this) : null;

    public void Dispose()
    {
        lock (_idle)
        {
            _disposed = true;
            while (_idle.TryPop(out var state))
            {
                state.Dispose();
            }
        }
    }

    private void Return(SlotState state, TimeSpan held)
    {
        lock (_idle)
        {
            if (_disposed)
            {
                state.Dispose();
            }
            else
            {
                _idle.Push(state);
            }
        }
        _slotTime.Observe(held);
        _gate.Release(1);
    }

    private void LeaveHeavy(TimeSpan held)
    {
        _heavyTime.Observe(held);
        _heavy.Release(1);
    }

    /// <summary>A permit of the heavy class. Dispose gives it back, once.</summary>
    internal sealed class HeavyPermit(CpuSlots owner) : IDisposable
    {
        private readonly long _since = Stopwatch.GetTimestamp();
        private int _returned;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _returned, 1) == 0)
            {
                owner.LeaveHeavy(Stopwatch.GetElapsedTime(_since));
            }
        }
    }

    /// <summary>
    /// One rental. A new object each time, so a second Dispose, or a use after it, cannot touch the slot of the
    /// request that came next.
    /// </summary>
    internal sealed class SlotRental(CpuSlots owner, SlotState state) : ICpuSlot
    {
        private readonly long _since = Stopwatch.GetTimestamp();
        private SlotState? _state = state;

        public TimeSpan Held => Stopwatch.GetElapsedTime(_since);

        public T State<T>(Func<T> create)
            where T : class, IDisposable
        {
            var state = _state;
            ObjectDisposedException.ThrowIf(state is null, this);
            return state.Get(create);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _state, null) is { } state)
            {
                owner.Return(state, Held);
            }
        }
    }

    /// <summary>What stays with a slot: Skia paths, a PROJ context and the like. One object per type.</summary>
    internal sealed class SlotState : IDisposable
    {
        private readonly Dictionary<Type, IDisposable> _states = [];

        public T Get<T>(Func<T> create)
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

    /// <summary>How long the next one will wait, from the mean of the last uses.</summary>
    private sealed class WaitEstimate
    {
        private double _mean; // milliseconds

        public void Observe(TimeSpan held)
        {
            // Two threads may overwrite each other. One lost sample does not matter for a mean.
            var mean = Volatile.Read(ref _mean);
            Volatile.Write(ref _mean, mean + (held.TotalMilliseconds - mean) / 16);
        }

        /// <summary>Only with a real queue: one long use in the past must not refuse a request on an idle server.</summary>
        public bool IsTooLong(int waiting, int count, TimeSpan patience) =>
            patience != Timeout.InfiniteTimeSpan // which is -1 ms
            && waiting >= count
            && Volatile.Read(ref _mean) * (waiting + 1) / count > patience.TotalMilliseconds;
    }
}
