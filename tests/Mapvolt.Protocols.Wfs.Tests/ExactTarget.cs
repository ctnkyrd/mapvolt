using System.Buffers;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Gives exactly as many bytes as <see cref="GetSpan"/> asks for, at least 1. More than 4,096, more bytes than asked
/// for, and <see cref="GetMemory"/> are errors, because the target of a real page has no such promise.
/// </summary>
/// <param name="capacity">Room for the first bytes. A test that counts allocations gives enough for all.</param>
internal sealed class ExactTarget(int capacity = 4_096) : IBufferWriter<byte>
{
    private const int Most = 4_096;

    private byte[] _bytes = new byte[capacity];
    private int _used;
    private int _given;

    /// <summary>The request ends at this call of <see cref="GetSpan"/>, as when the client leaves. 0 is the first.</summary>
    public int EndsAt { get; init; } = int.MaxValue;
    public Exception? End { get; init; }
    public int Calls { get; private set; }

    public ReadOnlySpan<byte> Written => _bytes.AsSpan(0, _used);

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        if (Calls++ >= EndsAt)
        {
            throw End!;
        }
        if (sizeHint is < 0 or > Most)
        {
            throw new InvalidOperationException($"The writer asked for {sizeHint} bytes at once.");
        }
        _given = Math.Max(1, sizeHint);
        if (_bytes.Length - _used < _given)
        {
            Array.Resize(ref _bytes, Math.Max(_bytes.Length * 2, _used + _given));
        }
        var span = _bytes.AsSpan(_used, _given);
        span.Fill((byte)'#'); // the memory of a real page is not empty either
        return span;
    }

    public void Advance(int count)
    {
        if (count < 0 || count > _given)
        {
            throw new InvalidOperationException($"The writer reports {count} bytes and had room for {_given}.");
        }
        (_used, _given) = (_used + count, _given - count);
    }

    public Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException("Use GetSpan.");
}
