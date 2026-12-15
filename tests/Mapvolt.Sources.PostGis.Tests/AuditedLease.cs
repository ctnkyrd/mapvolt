using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A lease that writes down every mistake with its blocks instead of throwing. A call that was given up has nobody who
/// sees its error, so an exception of <c>TestLease</c> would stay silent there. A returned block is filled with garbage:
/// whoever still reads it, reads something wrong.
/// </summary>
/// <param name="limit">The most bytes that may be rented at once, with those that are asked for.</param>
internal sealed class AuditedLease(long limit = long.MaxValue) : IMemoryLease
{
    private readonly ConcurrentQueue<string> _mistakes = new();
    private long _rented;
    private int _blocks;
    private volatile bool _closed;
    private volatile bool _blocksMayStay;

    public IReadOnlyCollection<string> Mistakes => _mistakes;
    public int Blocks => Volatile.Read(ref _blocks);
    public bool BlocksMayStayCalled => _blocksMayStay;

    /// <summary>Called before a block is asked for. Throws in tests about a share that is used up.</summary>
    public Action? OnGrow { get; init; }

    public bool TryGrow(long bytes) => Interlocked.Read(ref _rented) + bytes <= limit;

    public ValueTask GrowAsync(long bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        OnGrow?.Invoke();
        return TryGrow(bytes)
            ? ValueTask.CompletedTask
            : throw new MapvoltException(ErrorKind.LimitReached, $"The request may have {limit} bytes.");
    }

    public INativeBlock Rent(int bytes)
    {
        ObjectDisposedException.ThrowIf(_closed, this); // as the lease of the server does
        Interlocked.Add(ref _rented, bytes);
        Interlocked.Increment(ref _blocks);
        return new Block(this, bytes);
    }

    public void BlocksMayStay()
    {
        if (_closed)
        {
            _mistakes.Enqueue("BlocksMayStay came after the lease was closed");
        }

        _blocksMayStay = true;
    }

    public void Dispose()
    {
        _closed = true;
        if (Blocks > 0 && !_blocksMayStay)
        {
            _mistakes.Enqueue($"closed with {Blocks} blocks, and nobody said that they may stay");
        }
    }

    private sealed class Block(AuditedLease lease, int length) : INativeBlock
    {
        private readonly UInt128[] _bytes = Garbage((length / 16) + 1);
        private int _returned;

        public Span<byte> Span
        {
            get
            {
                if (Volatile.Read(ref _returned) != 0)
                {
                    lease._mistakes.Enqueue($"used after its return: {Environment.StackTrace}");
                }

                return MemoryMarshal.AsBytes(_bytes.AsSpan())[..length];
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _returned, 1) != 0)
            {
                lease._mistakes.Enqueue($"returned twice: {Environment.StackTrace}");
                return;
            }

            MemoryMarshal.AsBytes(_bytes.AsSpan()).Fill(0xEE);
            Interlocked.Add(ref lease._rented, -length);
            Interlocked.Decrement(ref lease._blocks);
        }

        private static UInt128[] Garbage(int count)
        {
            var bytes = GC.AllocateUninitializedArray<UInt128>(count);
            MemoryMarshal.AsBytes(bytes.AsSpan()).Fill(0xCD);
            return bytes;
        }
    }
}
