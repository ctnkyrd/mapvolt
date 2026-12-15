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
    internal FeaturePage() { }

    public string ContentType => throw new NotImplementedException();

    /// <summary>All bytes of the answer.</summary>
    public long Length => throw new NotImplementedException();

    /// <summary>The number of rows that were written.</summary>
    public int Returned => throw new NotImplementedException();

    /// <summary>At least one more row matches.</summary>
    public bool More => throw new NotImplementedException();

    public ValueTask CopyToAsync(PipeWriter output, CancellationToken ct) => throw new NotImplementedException();

    public void Dispose() => throw new NotImplementedException();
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
