using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>Steps 5 to 8 of a GetFeature: what the request asks for, checked in their order. Part 10a builds it.</summary>
internal sealed class GetFeatureReader(IProjection projection)
{
    public GetFeature Read(WfsParameters parameters, Snapshot snapshot) =>
        throw new NotImplementedException($"Part 10a builds GetFeatureReader ({projection.GetType().Name}).");
}

/// <param name="HasPaging">COUNT or STARTINDEX was sent.</param>
internal sealed record GetFeature(
    FeatureType Type,
    ImmutableArray<AttributeColumn> Columns,
    bool HasGeometry,
    AnswerCrs Crs,
    PlacedBox? Box,
    RowFilter? Filter,
    int Count,
    long StartIndex,
    bool HasPaging,
    bool IsJson,
    bool IsHits
);
