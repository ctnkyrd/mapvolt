using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>Reads FILTER of version 2.0 into a tree of conditions. Needs no database, no slot and no waiting.</summary>
internal static class FilterReader
{
    /// <summary>Throws only <see cref="WfsException"/> with the locator <c>filter</c>.</summary>
    /// <param name="requested">The CRS of SRSNAME. Null if the request has none.</param>
    public static RowFilter Read(string xml, FeatureType type, AnswerCrs? requested, IProjection projection) =>
        throw new NotImplementedException();
}

/// <summary>A box in the units of its own CRS, east first. Part 10 replaces each one by <see cref="InBox"/>.</summary>
internal sealed record PlacedBox(Crs Crs, Box Box) : RowFilter
{
    /// <summary>The same tree with each box in the units of the table. Null from <paramref name="toTable"/>: nothing is left of it.</summary>
    public static ValueTask<RowFilter> ReplaceAllAsync(RowFilter filter, Func<PlacedBox, ValueTask<Box?>> toTable) =>
        throw new NotImplementedException();
}
