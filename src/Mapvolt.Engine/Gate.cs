using System.Diagnostics;

namespace Mapvolt.Engine;

/// <summary>
/// A number of units that requests take and give back. Waiting is first come, first served: a large request is not
/// overtaken by small ones behind it, unless it yields. Then those that fit may pass it, but only for the time it
/// names. After that nobody who comes later gets in before it, so its wait ends when those inside have gone.
/// </summary>
internal sealed class Gate(long size)
{
    private sealed class Waiter(long units, bool overtakes, TimeSpan yields)
        : TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        private readonly long _since = Stopwatch.GetTimestamp();

        public long Units { get; } = units;
        public bool Overtakes { get; } = overtakes;
        public bool Yields => Stopwatch.GetElapsedTime(_since) < yields;
    }

    private readonly Lock _lock = new();
    private readonly LinkedList<Waiter> _waiters = new();
    private long _used;

    public long Size { get; } = size;

    public long Used
    {
        get
        {
            lock (_lock)
            {
                return _used;
            }
        }
    }

    public int Waiting
    {
        get
        {
            lock (_lock)
            {
                return _waiters.Count;
            }
        }
    }

    /// <summary>
    /// Never waits. <paramref name="overtake"/> is for work that has begun already: it goes before those that wait
    /// to begin, because it holds what they need.
    /// </summary>
    public bool TryTake(long units, bool overtake = false)
    {
        lock (_lock)
        {
            if (units > Size - _used || (!overtake && !IsOpen))
            {
                return false;
            }
            _used += units;
            return true;
        }
    }

    /// <summary>
    /// False: not free within <paramref name="patience"/>, or larger than the gate. For
    /// <paramref name="overtake"/> see <see cref="TryTake"/>. With <paramref name="yields"/> others may pass the
    /// request for this time while it does not fit.
    /// </summary>
    public async ValueTask<bool> TakeAsync(
        long units,
        TimeSpan patience,
        CancellationToken ct,
        bool overtake = false,
        TimeSpan yields = default
    )
    {
        ct.ThrowIfCancellationRequested();
        LinkedListNode<Waiter> node;
        lock (_lock)
        {
            if (units > Size)
            {
                return false;
            }
            var next = _waiters.First;
            while (overtake && next is { Value.Overtakes: true })
            {
                next = next.Next;
            }
            if (units <= Size - _used && (overtake ? next == _waiters.First : IsOpen))
            {
                _used += units;
                return true;
            }
            var waiter = new Waiter(units, overtake, yields);
            node = overtake && next is not null ? _waiters.AddBefore(next, waiter) : _waiters.AddLast(waiter);
        }
        try
        {
            await node.Value.Task.WaitAsync(patience, ct).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return !Withdraw(node); // the units may have come in the same moment; then they are ours
        }
        catch (OperationCanceledException)
        {
            if (!Withdraw(node))
            {
                Release(units);
            }
            throw;
        }
    }

    public void Release(long units)
    {
        lock (_lock)
        {
            _used -= units;
            Serve();
        }
    }

    /// <summary>False: too late, the units were given to the waiter already.</summary>
    private bool Withdraw(LinkedListNode<Waiter> node)
    {
        lock (_lock)
        {
            if (node.List is null)
            {
                return false;
            }
            _waiters.Remove(node);
            Serve(); // the next one may be smaller
            return true;
        }
    }

    /// <summary>Whether a request that comes now, and fits, may go before all that wait.</summary>
    private bool IsOpen => _waiters.Count == 0 || _waiters.All(waiter => waiter.Yields);

    private void Serve()
    {
        for (LinkedListNode<Waiter>? node = _waiters.First, next; node is not null; node = next)
        {
            next = node.Next;
            if (node.Value.Units <= Size - _used)
            {
                _used += node.Value.Units;
                _waiters.Remove(node);
                node.Value.SetResult();
            }
            else if (!node.Value.Yields)
            {
                return;
            }
        }
    }
}
