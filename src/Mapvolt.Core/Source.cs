using System.Collections.Immutable;

namespace Mapvolt.Core;

// ---- source ----
public enum QueryPurpose
{
    Map,
    Features,
    Count,
    Build,
}

public sealed record PageRange(int Count, long StartIndex, ImmutableArray<object>? AfterKey);

public sealed record LayerQuery(
    CompiledLayer Layer,
    QueryPurpose Purpose,
    Box? Box,
    RowFilter? Filter,
    CompiledStyle? Style,
    double ScaleDenominator,
    double Tolerance, // largest rounding error in table units
    PageRange? Page
);

public sealed record DecodeResult(GeometryBatch Batch, int SkippedRows);

public interface IVectorSource
{
    ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct);

    /// <summary>All queries of one request on one connection. Chunks come layer by layer, rows in no order.</summary>
    IAsyncEnumerable<RawChunk> ReadAsync(IReadOnlyList<LayerQuery> queries, IMemoryLease memory, CancellationToken ct);

    DecodeResult Decode(RawChunk chunk, IMemoryLease memory);

    /// <summary>
    /// Null: this table has no counters. An implementation without polling throws <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct);
}
