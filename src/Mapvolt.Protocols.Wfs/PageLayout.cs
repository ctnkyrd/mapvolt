using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>
/// The CRS of the answer and its name as the client wrote it. NorthFirst belongs to the form of the name: only the URN
/// and the form http://www.opengis.net/def/crs can have it.
/// </summary>
internal sealed record AnswerCrs(Crs Crs, string Name, bool NorthFirst);

/// <summary>What a writer knows about its page before the first row.</summary>
internal sealed record PageLayout(
    CompiledLayer Layer,
    string Namespace,
    ImmutableArray<AttributeColumn> Columns, // to write, without the key that stands before them in the query
    bool HasGeometry, // false: the client did not ask for the geometry
    AnswerCrs Crs,
    long StartIndex,
    DateTimeOffset Time,
    string SchemaAddress, // DescribeFeatureType of this layer; all three addresses are complete
    string? Next, // the next page, for hits the first one; null for COUNT=0
    string? Previous // the page before, only for GML; null at the start, for COUNT=0 and for hits
);
