using System.Runtime.InteropServices;

namespace Mapvolt.Engine;

/// <summary>Counts native buffers. One per <see cref="MemoryBudget"/>, so nothing here is static.</summary>
internal sealed class NativeBufferCounter
{
    private long _liveBytes;
    private long _lostBuffers;
    private long _lostBytes;

    /// <summary>Bytes allocated and not yet freed.</summary>
    public long LiveBytes => Interlocked.Read(ref _liveBytes);

    /// <summary>Buffers that the garbage collector found without a Dispose. Always a bug in the server.</summary>
    public long LostBuffers => Interlocked.Read(ref _lostBuffers);

    public long LostBytes => Interlocked.Read(ref _lostBytes);

    public void Allocated(int length) => Interlocked.Add(ref _liveBytes, length);

    public void Freed(int length) => Interlocked.Add(ref _liveBytes, -length);

    public void Lost(int length)
    {
        Interlocked.Increment(ref _lostBuffers);
        Interlocked.Add(ref _lostBytes, length);
    }
}

/// <summary>
/// One piece of native memory, aligned to 64 bytes. The only place in the Engine with <c>unsafe</c>.
/// </summary>
/// <remarks>
/// Why this is safe:
/// <list type="bullet">
/// <item>The address never leaves this class. Others see a <see cref="Span{T}"/> of exactly the allocated
/// length, so every access is checked by the runtime.</item>
/// <item>The length is checked before the allocation and never changes. A buffer of length zero allocates
/// nothing and gives an empty span.</item>
/// <item>The memory is freed in one place, and an atomic exchange lets only the first Dispose get there.
/// After it <see cref="Span"/> throws.</item>
/// <item>The finalizer counts a forgotten buffer but does not free it. A span does not keep this object
/// alive, so code that still works on the span could otherwise write into freed memory. A leak that is
/// counted is the smaller harm.</item>
/// </list>
/// What the compiler cannot check: a span taken before Dispose must not be used after it. Therefore a
/// buffer has one owner, and only the owner disposes it, when nobody works on the span any more.
/// </remarks>
internal sealed unsafe class NativeBuffer : IDisposable
{
    public const int Alignment = 64;

    private readonly NativeBufferCounter _counter;
    private readonly int _length;
    private void* _address;
    private int _disposed;

    /// <summary>The content is undefined. In a debug build it is filled with 0xCD, so that nobody relies on zeros.</summary>
    public NativeBuffer(int length, NativeBufferCounter counter)
    {
        // Until the allocation has succeeded there is nothing to count, also when the constructor throws.
        GC.SuppressFinalize(this);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentNullException.ThrowIfNull(counter);
        _counter = counter;
        _length = length;
        if (length == 0)
        {
            return;
        }
        _address = NativeMemory.AlignedAlloc((nuint)length, Alignment); // throws OutOfMemoryException, never null
        counter.Allocated(length);
        GC.ReRegisterForFinalize(this);
        Mark(0xCD);
    }

    ~NativeBuffer() => _counter.Lost(_length);

    public int Length => _length;

    public Span<byte> Span
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return new Span<byte>(_address, _length);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        GC.SuppressFinalize(this);
        if (_address == null)
        {
            return;
        }
        Mark(0xDD);
        NativeMemory.AlignedFree(_address);
        _address = null;
        _counter.Freed(_length);
    }

    [System.Diagnostics.Conditional("DEBUG")]
    private void Mark(byte value) => new Span<byte>(_address, _length).Fill(value);
}
