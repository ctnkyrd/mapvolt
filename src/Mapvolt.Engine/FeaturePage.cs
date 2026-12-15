using System.Collections.Immutable;
using System.IO.Pipelines;
using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>
/// One page. Everything is checked by now. Box and Filter are in table units, east first.
/// </summary>
/// <param name="Columns">Those to write, in the order of the schema. The Engine puts the key before them.</param>
/// <param name="Crs">Of the answer.</param>
public sealed record FeatureRequest(
    CompiledLayer Layer,
    Box? Box,
    RowFilter? Filter,
    int Count,
    long StartIndex,
    ImmutableArray<string> Columns,
    Crs Crs
);

/// <summary>The finished bytes and the memory behind them. Whoever gets it disposes it.</summary>
/// <remarks>
/// Dispose may come while the page is sent, from another thread. The blocks are then returned when sending has ended,
/// never while it reads them: native memory that is freed under a span would be read anyway.
/// </remarks>
public sealed class FeaturePage : IDisposable
{
    private const int Idle = 0;
    private const int Sending = 1;
    private const int Disposed = 2;

    private readonly NativeWriter _bytes;
    private readonly MemoryLease _memory;
    private int _state;

    internal FeaturePage(NativeWriter bytes, MemoryLease memory, string contentType, int returned, bool more)
    {
        (_bytes, _memory) = (bytes, memory);
        (ContentType, Returned, More) = (contentType, returned, more);
    }

    public string ContentType { get; }

    /// <summary>All bytes of the answer.</summary>
    public long Length => _bytes.Length;

    /// <summary>The number of rows that were written.</summary>
    public int Returned { get; }

    /// <summary>At least one more row matches.</summary>
    public bool More { get; }

    /// <summary>Returns early if the client has left. After Dispose there is nothing to send, and that is an error.</summary>
    public async ValueTask CopyToAsync(PipeWriter output, CancellationToken ct)
    {
        switch (Interlocked.CompareExchange(ref _state, Sending, Idle))
        {
            case Disposed:
                throw new ObjectDisposedException(nameof(FeaturePage));
            case Sending:
                throw new InvalidOperationException("The page is being sent already.");
        }
        try
        {
            await _bytes.CopyToAsync(output, ct).ConfigureAwait(false);
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _state, Idle, Sending) == Disposed)
            {
                Free();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _state, Disposed) == Idle)
        {
            Free();
        }
    }

    private void Free()
    {
        _bytes.Dispose();
        _memory.Dispose();
    }
}

/// <summary>A row of the page that cannot be written.</summary>
/// <param name="key">The texts of its key columns, null for NULL.</param>
/// <param name="hasNoPlace">
/// True: it has no place in the CRS of the answer. False: the stored shape is the reason.
/// </param>
public sealed class UnwritableFeatureException(ImmutableArray<string?> key, bool hasNoPlace) : Exception
{
    public ImmutableArray<string?> Key { get; } = key;

    public bool HasNoPlace { get; } = hasNoPlace;
}
