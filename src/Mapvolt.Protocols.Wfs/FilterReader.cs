using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>Reads FILTER of version 2.0 into a tree of conditions. Needs no database, no slot and no waiting.</summary>
internal static class FilterReader
{
    /// <summary>Throws only <see cref="WfsException"/> with the locator <c>filter</c>. The layer must be available.</summary>
    /// <param name="requested">The CRS of SRSNAME. Null if the request has none.</param>
    /// <param name="features">The namespace of the features; null means <see cref="FeatureTypes.DefaultNamespace"/>.</param>
    public static RowFilter Read(
        string xml,
        FeatureType type,
        AnswerCrs? requested,
        IProjection projection,
        string? features = null
    ) => new FilterParser(type, requested, projection, features ?? FeatureTypes.DefaultNamespace).Read(xml);
}

/// <summary>A box in the units of its own CRS, east first. Part 10 replaces each one by <see cref="InBox"/>.</summary>
internal sealed record PlacedBox(Crs Crs, Box Box) : RowFilter
{
    /// <summary>
    /// The same tree with each box in the units of the table. Null from <paramref name="toTable"/>: nothing is left of
    /// it. It calls itself once per level, which is fine for the 32 levels that the reader lets through.
    /// </summary>
    public static async ValueTask<RowFilter> ReplaceAllAsync(
        RowFilter filter,
        Func<PlacedBox, ValueTask<Box?>> toTable
    ) =>
        filter switch
        {
            PlacedBox placed => await toTable(placed) is { } box ? new InBox(box) : new Or([]),
            AllOf all => new AllOf(await ReplaceAsync(all.Items, toTable)),
            Or or => new Or(await ReplaceAsync(or.Items, toTable)),
            Not not => new Not(await ReplaceAllAsync(not.Item, toTable)),
            _ => filter,
        };

    private static async ValueTask<ImmutableArray<RowFilter>> ReplaceAsync(
        ImmutableArray<RowFilter> items,
        Func<PlacedBox, ValueTask<Box?>> toTable
    )
    {
        var result = ImmutableArray.CreateBuilder<RowFilter>(items.Length);
        foreach (var item in items)
        {
            result.Add(await ReplaceAllAsync(item, toTable));
        }
        return result.MoveToImmutable();
    }
}
