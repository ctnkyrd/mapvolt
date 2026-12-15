using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>
/// The answers of DescribeFeatureType for one snapshot: one piece of bytes for each available type, plus head and end.
/// They are made once and never copied.
/// </summary>
internal sealed class Schemas(Snapshot snapshot)
{
    /// <summary>The pieces of one schema with these types, in this order.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> Of(ImmutableArray<FeatureType> types) =>
        throw new NotImplementedException($"{types.Length} types of revision {snapshot.Revision}");
}
