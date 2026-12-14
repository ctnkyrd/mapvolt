using System.Runtime.InteropServices;
using Mapvolt.Core;

namespace Mapvolt.Testing;

/// <summary>
/// A lease on plain arrays. It counts what is rented, fills every block with garbage, and fails when a block
/// is returned twice or touched after its return.
/// </summary>
internal sealed class TestLease : IMemoryLease
{
    private long _rented;
    private int _blocks;
    private int _blocksMayStay;

    public long Rented => Interlocked.Read(ref _rented);
    public int Blocks => Volatile.Read(ref _blocks);
    public long Peak { get; private set; }
    public long Granted { get; private set; }

    /// <summary>Called instead of waiting. Throws or delays in tests about memory.</summary>
    public Func<long, CancellationToken, ValueTask>? OnGrow { get; init; }

    public bool TryGrow(long bytes) => true;

    public ValueTask GrowAsync(long bytes, CancellationToken ct)
    {
        Granted += bytes;
        return OnGrow?.Invoke(bytes, ct) ?? ValueTask.CompletedTask;
    }

    public INativeBlock Rent(int bytes)
    {
        Interlocked.Increment(ref _blocks);
        Peak = Math.Max(Peak, Interlocked.Add(ref _rented, bytes));
        return new Block(this, bytes);
    }

    /// <summary>The source said that a call it gave up still holds blocks. They may come back after the lease is closed.</summary>
    public bool BlocksMayStayCalled => Volatile.Read(ref _blocksMayStay) != 0;

    public void BlocksMayStay() => Volatile.Write(ref _blocksMayStay, 1);

    public void Dispose()
    {
        if (!BlocksMayStayCalled)
        {
            Assert.Equal(0, Rented);
        }
    }

    private sealed class Block : INativeBlock
    {
        private readonly TestLease _lease;
        private readonly int _length;
        private UInt128[]? _bytes; // aligned like a native block

        public Block(TestLease lease, int length)
        {
            (_lease, _length) = (lease, length);
            _bytes = GC.AllocateUninitializedArray<UInt128>((length / 16) + 1);
            Span.Fill(0xCD);
        }

        public Span<byte> Span
        {
            get
            {
                ObjectDisposedException.ThrowIf(_bytes is null, this);
                return MemoryMarshal.AsBytes(_bytes.AsSpan())[.._length];
            }
        }

        public void Dispose()
        {
            ObjectDisposedException.ThrowIf(_bytes is null, this);
            _bytes = null;
            Interlocked.Add(ref _lease._rented, -_length);
            Interlocked.Decrement(ref _lease._blocks);
        }
    }
}

internal sealed class TestSlot : ICpuSlot
{
    private readonly Dictionary<Type, IDisposable> _states = [];

    public T State<T>(Func<T> create)
        where T : class, IDisposable
    {
        if (!_states.TryGetValue(typeof(T), out var state))
        {
            _states[typeof(T)] = state = create();
        }

        return (T)state;
    }

    public void Dispose()
    {
        foreach (var state in _states.Values)
        {
            state.Dispose();
        }
    }
}
