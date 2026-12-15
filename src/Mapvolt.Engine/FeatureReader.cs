using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>Numbers of the design that are not in the document. Tests make them smaller.</summary>
internal sealed record FeatureRules
{
    /// <summary>The normal class waits this long for its first slot, or for memory at the door.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>A page that asks for more features than this is in the heavy class.</summary>
    public int HeavyCount { get; init; } = 10_000;

    /// <summary>Booked before the query begins.</summary>
    public long FirstBytes { get; init; } = MemoryBudget.WorkBytes;
}

/// <summary>Reads pages of features. One instance for the server. Owns neither the budget nor the slots.</summary>
public sealed class FeatureReader
{
    public FeatureReader(IVectorSources sources, IProjection projection, MemoryBudget budget, CpuSlots slots)
        : this(sources, projection, budget, slots, new FeatureRules()) { }

    internal FeatureReader(
        IVectorSources sources,
        IProjection projection,
        MemoryBudget budget,
        CpuSlots slots,
        FeatureRules rules
    ) { }

    public ValueTask<FeaturePage> ReadAsync(
        FeatureRequest request,
        IFeatureWriter writer,
        LimitSettings limits,
        CancellationToken ct
    ) => throw new NotImplementedException();

    /// <summary>The number of features. Exact or an error, never an estimate.</summary>
    public ValueTask<long> CountAsync(
        CompiledLayer layer,
        Box? box,
        RowFilter? filter,
        LimitSettings limits,
        CancellationToken ct
    ) => throw new NotImplementedException();

    /// <summary>A box of a request in table units. Null: nothing is left of it.</summary>
    public ValueTask<Box?> ToTableAsync(
        Crs from,
        Box box,
        CompiledLayer layer,
        LimitSettings limits,
        CancellationToken ct
    ) => throw new NotImplementedException();
}
