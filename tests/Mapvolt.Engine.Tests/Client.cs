using System.Buffers;
using System.IO.Pipelines;

namespace Mapvolt.Engine.Tests;

/// <summary>Takes an answer and remembers how it came. It can leave in the middle.</summary>
internal sealed class Client : PipeWriter
{
    private readonly ArrayBufferWriter<byte> _bytes = new();
    private int _flushed;

    /// <summary>The number of flushes after which nobody reads any more.</summary>
    public int StaysFor { get; init; } = int.MaxValue;

    /// <summary>The number of flushes after which the server itself ends the connection.</summary>
    public int CancelledAfter { get; init; } = int.MaxValue;

    public Action? OnFlush { get; init; }

    public List<int> Flushes { get; } = [];

    public ReadOnlySpan<byte> Bytes => _bytes.WrittenSpan;

    public override Memory<byte> GetMemory(int sizeHint = 0) => _bytes.GetMemory(sizeHint);

    public override Span<byte> GetSpan(int sizeHint = 0) => _bytes.GetSpan(sizeHint);

    public override void Advance(int bytes) => _bytes.Advance(bytes);

    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Flushes.Add(_bytes.WrittenCount - _flushed);
        _flushed = _bytes.WrittenCount;
        OnFlush?.Invoke();
        return new(new FlushResult(Flushes.Count >= CancelledAfter, Flushes.Count >= StaysFor));
    }

    public override void CancelPendingFlush() => throw new NotSupportedException();

    public override void Complete(Exception? exception = null) => throw new NotSupportedException();
}
