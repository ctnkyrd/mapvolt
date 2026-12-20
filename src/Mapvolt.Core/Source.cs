using System.Collections.Immutable;

namespace Mapvolt.Core;

// ---- source ----
public enum QueryPurpose
{
    Map,
    Features,

    /// <summary>The answer is one chunk with one row, whose value 0 is the number of rows.</summary>
    Count,
    Build,
}

/// <summary>
/// AfterKey: one text per key column, as <see cref="RawChunk.TryValue"/> gave it. Only where the key is unique.
/// </summary>
public sealed record PageRange(int Count, long StartIndex, ImmutableArray<string>? AfterKey);

/// <summary>
/// Columns is for Features only: first the columns of the key, then the columns to write, in their order. A column of
/// the key that is also written stands in both parts.
/// </summary>
public sealed record LayerQuery(
    CompiledLayer Layer,
    QueryPurpose Purpose,
    Box? Box,
    RowFilter? Filter,
    CompiledStyle? Style,
    double ScaleDenominator,
    double Tolerance, // largest rounding error in table units
    PageRange? Page,
    ImmutableArray<string> Columns = default
);

/// <summary>A skipped row has no shape in the batch. A row without geometry has one, of the kind Empty.</summary>
public sealed record DecodeResult(GeometryBatch Batch, int SkippedRows)
{
    public int FirstSkipped { get; init; } = -1; // row in the chunk; -1: none
}

public interface IVectorSource
{
    /// <summary>
    /// Compares the layer with its table and returns the facts. <see cref="ErrorKind.SourceUnavailable"/> and
    /// <see cref="ErrorKind.Busy"/> say nothing about the layer. Any other error means that the layer does not fit its
    /// table, and its text names the layer. A condition of <see cref="LayerDefinition.Filter"/> or of
    /// <see cref="LayerDefinition.StyleConditions"/> that the source could not turn into a query is refused here, with
    /// <see cref="ErrorKind.InvalidParameter"/>, never later by a read. For a style condition the text also names the
    /// style and the rule.
    /// </summary>
    ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct);

    /// <summary>All queries of one request on one connection. Chunks come layer by layer, rows in no order.</summary>
    IAsyncEnumerable<RawChunk> ReadAsync(IReadOnlyList<LayerQuery> queries, IMemoryLease memory, CancellationToken ct);

    DecodeResult Decode(RawChunk chunk, IMemoryLease memory);

    /// <summary>
    /// Null: this table has no counters. An implementation without polling throws <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct);
}
