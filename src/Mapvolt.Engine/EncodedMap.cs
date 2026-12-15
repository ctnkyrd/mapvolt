using System.Buffers;
using System.Collections.Immutable;
using System.IO.Pipelines;
using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>
/// Collects the encoded picture in native blocks. Only spans: a <see cref="Memory{T}"/> over native memory would need
/// a third file with pointers, and no encoder asks for it.
/// </summary>
/// <param name="most">More bytes than this are an error: <see cref="ErrorKind.LimitReached"/>.</param>
internal sealed class NativeWriter(IMemoryLease memory, CancellationToken ct = default, long most = long.MaxValue)
    : IBufferWriter<byte>,
        IDisposable
{
    private const int FirstBlock = 64 << 10;
    private const int LargestBlock = 1 << 20;

    private readonly List<(INativeBlock Block, int Length)> _full = [];
    private INativeBlock? _block;
    private int _used;

    public long Length { get; private set; }

    public int Blocks => _full.Count;

    public ReadOnlySpan<byte> this[int block] => _full[block].Block.Span[.._full[block].Length];

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        ct.ThrowIfCancellationRequested(); // the only place where a request can end during encoding
        if (_block is null || _block.Span.Length - _used < Math.Max(1, sizeHint))
        {
            Finish();
            _block = memory.Rent(Math.Max(sizeHint, Math.Min(LargestBlock, FirstBlock << Math.Min(_full.Count, 4))));
        }
        return _block.Span[_used..];
    }

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, (_block?.Span.Length ?? 0) - _used);
        _used += count;
        Length += count;
        if (Length > most)
        {
            throw new NotImplementedException();
        }
    }

    public Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException("Use GetSpan.");

    /// <summary>Ends writing.</summary>
    public void Finish()
    {
        if (_block is { } block)
        {
            _full.Add((block, _used));
            _block = null;
            _used = 0;
        }
    }

    /// <summary>Sends everything in pieces, so that a <see cref="PacedWriter"/> sees the progress of the client.</summary>
    public ValueTask CopyToAsync(PipeWriter output, CancellationToken ct) => throw new NotImplementedException();

    public void Dispose()
    {
        Finish();
        foreach (var (block, _) in _full)
        {
            block.Dispose();
        }
        _full.Clear();
    }
}

/// <summary>Owns the encoded bytes and the lease they come from, until the protocol has sent them.</summary>
internal sealed class EncodedMap(
    NativeWriter bytes,
    MemoryLease memory,
    string contentType,
    ImmutableArray<(string Stage, double Milliseconds)> timings,
    int featureCount,
    ImmutableArray<(string Layer, int Rows)> skippedRows
) : MapResult
{
    private const int Piece = 32 << 10;

    public override string ContentType => contentType;
    public override long Length { get; } = bytes.Length;
    public override ImmutableArray<(string Stage, double Milliseconds)> Timings => timings;
    public override int FeatureCount => featureCount;
    public override ImmutableArray<(string Layer, int Rows)> SkippedRows => skippedRows;

    public override async ValueTask CopyToAsync(PipeWriter output, CancellationToken ct)
    {
        for (var block = 0; block < bytes.Blocks; block++)
        {
            var sent = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var rest = bytes[block][sent..];
                if (rest.IsEmpty)
                {
                    break;
                }
                var piece = rest[..Math.Min(Piece, rest.Length)];
                piece.CopyTo(output.GetSpan(piece.Length));
                output.Advance(piece.Length);
                sent += piece.Length;
                var flushed = await output.FlushAsync(ct).ConfigureAwait(false);
                if (flushed.IsCompleted)
                {
                    return; // the reader is gone, nobody wants the rest
                }
                if (flushed.IsCanceled)
                {
                    throw new OperationCanceledException("Sending the picture was cancelled.");
                }
            }
        }
    }

    public override void Dispose()
    {
        bytes.Dispose();
        memory.Dispose();
    }
}
