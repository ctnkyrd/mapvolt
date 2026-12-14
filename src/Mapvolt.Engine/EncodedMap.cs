using System.Buffers;
using System.Collections.Immutable;
using System.IO.Pipelines;
using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>
/// Collects the bytes of an answer in native blocks. Only spans: a <see cref="Memory{T}"/> over native memory would need
/// a third file with pointers, and no writer asks for it.
/// </summary>
/// <param name="most">More bytes than this are an error: <see cref="Texts.Page"/>.</param>
internal sealed class NativeWriter(IMemoryLease memory, CancellationToken ct = default, long most = long.MaxValue)
    : IBufferWriter<byte>,
        IDisposable
{
    private const int FirstBlock = 64 << 10;
    private const int LargestBlock = 1 << 20;
    private const int Piece = 32 << 10;

    private readonly List<(INativeBlock Block, int Length)> _full = [];
    private INativeBlock? _block;
    private int _used;
    private int _head; // the block that is sent first

    public long Length { get; private set; }

    public int Blocks => _full.Count;

    /// <summary>In the order in which they are sent.</summary>
    public ReadOnlySpan<byte> this[int block]
    {
        get
        {
            var (content, length) = _full[(_head + block) % _full.Count];
            return content.Span[..length];
        }
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        ct.ThrowIfCancellationRequested(); // the only place where a request can end while it writes
        if (_block is null || _block.Span.Length - _used < Math.Max(1, sizeHint))
        {
            Finish();
            var size = FirstBlock << Math.Min(_full.Count - _head, 4);
            _block = memory.Rent(Math.Max(sizeHint, Math.Min(LargestBlock, size)));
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
            throw Texts.Page(most);
        }
    }

    public Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException("Use GetSpan.");

    /// <summary>What is written from here on is sent before everything else.</summary>
    public void BeginHead()
    {
        Finish();
        _head = _full.Count;
    }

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
    public async ValueTask CopyToAsync(PipeWriter output, CancellationToken ct)
    {
        for (var block = 0; block < Blocks; block++)
        {
            var sent = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var rest = this[block][sent..];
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
                    throw new OperationCanceledException("Sending the answer was cancelled.");
                }
            }
        }
    }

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
    public override string ContentType => contentType;
    public override long Length { get; } = bytes.Length;
    public override ImmutableArray<(string Stage, double Milliseconds)> Timings => timings;
    public override int FeatureCount => featureCount;
    public override ImmutableArray<(string Layer, int Rows)> SkippedRows => skippedRows;

    public override ValueTask CopyToAsync(PipeWriter output, CancellationToken ct) => bytes.CopyToAsync(output, ct);

    public override void Dispose()
    {
        bytes.Dispose();
        memory.Dispose();
    }
}
