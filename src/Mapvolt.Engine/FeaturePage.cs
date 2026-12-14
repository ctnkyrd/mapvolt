using System.Collections.Immutable;
using System.IO.Pipelines;
using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>
/// One page. Everything is checked by now. Box and Filter are in table units, east first.
/// </summary>
/// <param name="Columns">Those to write, in the order of the table. The Engine puts the key before them.</param>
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
public sealed class FeaturePage : IDisposable
{
    private readonly NativeWriter _bytes;
    private readonly MemoryLease _memory;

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

    /// <summary>Returns early if the client has left.</summary>
    public ValueTask CopyToAsync(PipeWriter output, CancellationToken ct) => _bytes.CopyToAsync(output, ct);

    public void Dispose()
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
