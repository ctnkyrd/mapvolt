using System.Collections.Immutable;

namespace Mapvolt.Core;

// ---- overviews ----
public readonly record struct OverviewKey(string Layer, string BuildDigest, ulong DataVersion);

public enum PlaneKind : byte
{
    Area,
    OutlineLength,
    LineLength,
}

public readonly record struct OverviewPlane(PlaneKind Kind, int ClassIndex); // -1: all classes together

/// <summary>
/// Grid: EPSG:3857, levels as in web maps. No planes: only the count grid, for small tables, lines and points.
/// </summary>
public sealed record OverviewShape(
    int CoarsestLevel,
    int FinestLevel,
    ImmutableArray<uint> Classes,
    ImmutableArray<OverviewPlane> Planes,
    bool HasOverlaps,
    Box Extent
);

public interface IOverviewStore
{
    IOverview? Open(OverviewKey key); // reference counted
    IOverviewWriter Create(OverviewKey key, OverviewShape shape);
    void Retire(OverviewKey key); // deletes after the last reader
}

public interface IOverview : IDisposable
{
    OverviewShape Shape { get; }

    /// <summary>One block of 256 x 256 cells. False: the block is empty.</summary>
    bool ReadBlock(int level, int x, int y, int plane, Span<byte> values);

    long CountRows(Box box, ReadOnlySpan<int> classIndexes);
}

/// <summary>Dispose without Commit deletes the file.</summary>
public interface IOverviewWriter : IDisposable
{
    void WriteBlock(int level, int x, int y, int plane, ReadOnlySpan<byte> values);
    void WriteCounts(ReadOnlySpan<int> counts);
    void Commit();
}
