using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>
/// What one request holds of a share. It takes from the share in steps of 4 MB and gives back what it no longer
/// needs. Used by two threads at once: one reads, one works in a slot.
/// </summary>
/// <remarks>
/// Who returns what: every block is returned by its owner. Closing the lease gives back the rest. If a block is
/// still rented then, a debug build fails; a release build keeps its bytes counted until the block comes back,
/// because the memory is really in use.
/// </remarks>
internal sealed class MemoryLease : IMemoryLease
{
    internal const long Step = 4L << 20;

    /// <summary>
    /// What <see cref="GrowAsync"/> leaves free when it is asked for a map. The reader runs ahead of the decoder; if
    /// it could take the last bytes, the result of a map would depend on which of the two was faster.
    /// </summary>
    internal const long RoomForDecoding = 3L << 20;

#if DEBUG
    private const bool FailOnOpenBlocks = true;
#else
    private const bool FailOnOpenBlocks = false;
#endif

    private readonly Lock _lock = new();
    private readonly Gate _share;
    private readonly NativeBufferCounter _counter;
    private readonly long _limit;
    private readonly Func<long, MapvoltException> _limitReached;
    private readonly long _room;
    private readonly bool _failOnOpenBlocks;
    private readonly ServerLoad? _load; // null: not a map
    private readonly BookingKind _kind;

    private long _minimum;
    private long _held;
    private long _rented;
    private long _promised; // by TryGrow or GrowAsync, not rented yet
    private int _blocks;
    private int _unfinished; // pieces of work of this request that will still return blocks
    private bool _closed;
    private volatile bool _blocksMayStay;
    private TaskCompletionSource? _changed;

    /// <summary>The caller has taken <paramref name="minimum"/> bytes from the share already.</summary>
    public MemoryLease(
        Gate share,
        NativeBufferCounter counter,
        long minimum,
        long limit,
        Func<long, MapvoltException> limitReached,
        long room = 0,
        bool failOnOpenBlocks = FailOnOpenBlocks,
        ServerLoad? load = null,
        BookingKind kind = default
    )
    {
        _share = share;
        _counter = counter;
        (_load, _kind) = (load, kind);
        _minimum = _held = minimum;
        _load?.Book(kind, minimum);
        _limit = limit;
        _limitReached = limitReached;
        _room = room;
        _failOnOpenBlocks = failOnOpenBlocks;
    }

    /// <summary>The other lease of the same request, if there is one.</summary>
    public MemoryLease? Sibling { get; init; }

    public long Held => Interlocked.Read(ref _held);

    private enum Growth
    {
        Done,
        LimitReached,
        ShareUsedUp,
    }

    /// <summary>
    /// Makes sure that <paramref name="bytes"/> can be rented beside what is rented now. Asking twice does not
    /// add up, so it can stand before every Rent.
    /// </summary>
    public bool TryGrow(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            return Promise(bytes) == Growth.Done;
        }
    }

    public async ValueTask GrowAsync(long bytes, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Task changed;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                var growth = Promise(bytes + _room);
                if (growth == Growth.Done)
                {
                    return;
                }
                if (_unfinished == 0)
                {
                    throw Error(growth, _rented + bytes + _room);
                }
                _changed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                changed = _changed.Task;
            }
            await changed.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Never waits. Work in a slot may need more than was promised, for example when a chunk unpacks to many times
    /// its size. It then takes more from the share, also beyond the limit of the request, because this memory comes
    /// back when the chunk is done. The limit for rows that stay is checked by the map itself.
    /// </summary>
    public INativeBlock Rent(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        var charge = ((long)bytes + NativeBuffer.Alignment - 1) / NativeBuffer.Alignment * NativeBuffer.Alignment;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_rented + charge > _held && !Take(_rented + charge, long.MaxValue))
            {
                throw Error(Growth.ShareUsedUp, _rented + charge);
            }
            _rented += charge;
            _promised = Math.Max(0, _promised - charge);
            _blocks++;
        }
        try
        {
            return new Block(this, new NativeBuffer(bytes, _counter), charge);
        }
        catch
        {
            Return(charge);
            throw;
        }
    }

    /// <summary>
    /// Counts memory that somebody else takes outside the pool, until the result is disposed. Like
    /// <see cref="Rent"/> it may go beyond the limit of the request, never beyond the share. Null: not free.
    /// </summary>
    public IDisposable? TryBook(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_rented + bytes > _held && !Take(_rented + bytes, long.MaxValue))
            {
                return null;
            }
            return Book(bytes);
        }
    }

    /// <summary>
    /// The same, but waits. The request holds memory that others may wait for, so the time must be short: two
    /// requests that wait for each other both end with it. Null: not free within <paramref name="patience"/>.
    /// </summary>
    public async ValueTask<IDisposable?> BookAsync(long bytes, TimeSpan patience, CancellationToken ct)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            GiveBack(_held - Math.Max(_minimum, _rented + _promised)); // what only lies in reserve may help others
        }
        if (!await _share.TakeAsync(bytes, patience, ct, overtake: true).ConfigureAwait(false))
        {
            return TryBook(bytes); // with what the request holds itself
        }
        lock (_lock)
        {
            Hold(bytes);
            return Book(bytes);
        }
    }

    /// <summary>
    /// A booking of <paramref name="bytes"/> would fail also if nobody else held anything, so waiting cannot help.
    /// It compares what <see cref="TryBook"/> compares. Decided by the bytes, not by who else holds some: they may
    /// leave between the failed attempt and this line.
    /// </summary>
    public bool IsTooLarge(long bytes)
    {
        lock (_lock)
        {
            return _rented + bytes > Most;
        }
    }

    /// <summary>What the share can give to the rows of this request if nobody else uses it.</summary>
    public long Most => _share.Size - (Sibling?.Held ?? 0);

    private Booking Book(long bytes)
    {
        _rented += bytes;
        _blocks++;
        _load?.Book(_kind, -bytes);
        _load?.Book(BookingKind.PolygonFills, bytes);
        return new Booking(this, bytes);
    }

    /// <summary>Announces work that will return blocks: while there is some, <see cref="GrowAsync"/> waits.</summary>
    public void WorkBegins()
    {
        lock (_lock)
        {
            _unfinished++;
        }
    }

    public void WorkEnds()
    {
        lock (_lock)
        {
            _unfinished--;
            Wake();
        }
    }

    /// <summary>Keeps only what is rented. Nothing more will be needed.</summary>
    public void Shrink()
    {
        lock (_lock)
        {
            _minimum = 0;
            _promised = 0;
            GiveBack(_held - _rented);
        }
    }

    /// <inheritdoc />
    public void BlocksMayStay() => _blocksMayStay = true;

    public void Dispose()
    {
        int open;
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }
            _closed = true;
            open = _blocks;
            GiveBack(_held - _rented);
            Wake();
        }
        if (open > 0 && _failOnOpenBlocks && !_blocksMayStay)
        {
            throw new InvalidOperationException($"A lease was closed while {open} of its blocks were still rented.");
        }
    }

    private void Return(long charge)
    {
        lock (_lock)
        {
            _rented -= charge;
            _blocks--;
            if (_closed)
            {
                GiveBack(charge);
                return;
            }
            // One step stays in reserve, so that reading does not go to the share for every chunk.
            GiveBack((_held - Rounded(_rented + _promised) - Step) / Step * Step);
            Wake();
        }
    }

    private Growth Promise(long bytes)
    {
        var wanted = _rented + bytes;
        if (wanted > _held)
        {
            if (wanted > _limit)
            {
                return Growth.LimitReached;
            }
            if (!Take(wanted, _limit))
            {
                return Growth.ShareUsedUp;
            }
        }
        _promised = Math.Max(_promised, bytes);
        return Growth.Done;
    }

    private bool Take(long wanted, long limit)
    {
        // A whole step if there is one, otherwise exactly what is needed.
        var rounded = Math.Max(wanted, Math.Min(Rounded(wanted), limit));
        foreach (var target in (ReadOnlySpan<long>)[rounded, wanted])
        {
            if (_share.TryTake(target - _held, overtake: true))
            {
                Hold(target - _held);
                return true;
            }
        }
        return false;
    }

    /// <summary>The minimum plus whole steps.</summary>
    private long Rounded(long bytes) =>
        bytes <= _minimum ? _minimum : _minimum + (bytes - _minimum + Step - 1) / Step * Step;

    /// <summary>Every later change of <see cref="_held"/>, so the kinds always add up to the share.</summary>
    private void Hold(long change)
    {
        _held += change;
        _load?.Book(_kind, change);
    }

    private void GiveBack(long bytes)
    {
        if (bytes > 0)
        {
            Hold(-bytes);
            _share.Release(bytes);
        }
    }

    private void Wake()
    {
        _changed?.SetResult();
        _changed = null;
    }

    /// <param name="wanted">All that the request would hold with the bytes it asked for.</param>
    private MapvoltException Error(Growth growth, long wanted)
    {
        if (growth == Growth.LimitReached)
        {
            return _limitReached(_limit - _minimum);
        }
        // Trying again does not help if the request is too large for this server. Decided by the bytes, not by who
        // else holds some: they may leave between the failed attempt and this line.
        return wanted > Most ? _limitReached(Most) : Texts.Busy("memory while growing");
    }

    private sealed class Booking(MemoryLease lease, long bytes) : IDisposable
    {
        private int _returned;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _returned, 1) == 0)
            {
                lease._load?.Book(BookingKind.PolygonFills, -bytes);
                lease._load?.Book(lease._kind, bytes);
                lease.Return(bytes);
            }
        }
    }

    private sealed class Block(MemoryLease lease, NativeBuffer buffer, long charge) : INativeBlock
    {
        private int _returned;

        public Span<byte> Span => buffer.Span;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _returned, 1) == 0)
            {
                buffer.Dispose();
                lease.Return(charge);
            }
        }
    }
}
