using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

/// <summary>
/// Another projection and one zone, in which a degree has 100,000 m both ways and 30 degrees east is 500,000 m. Its way
/// to degrees follows from the extent: east of the zone all of it lies one degree further west. As the contract says,
/// a pair with the zone needs the operation on exactly one side, and a pair without one goes to the other projection.
/// </summary>
internal sealed class ZoneProjection(IProjection inner) : IProjection
{
    /// <summary>From 28.5 to 31.5 degrees east and from 36 to 43 degrees north.</summary>
    public static readonly Crs Zone = new("EPSG:5254", true, false, 1, new Box(350_000, 3_600_000, 650_000, 4_300_000));

    /// <summary>Known, but no operation leads out of it.</summary>
    public static readonly Crs NoWay = Zone with { Id = "EPSG:5257" };

    /// <summary>The systems and extents that were connected.</summary>
    public ConcurrentQueue<(string Id, Box? Extent)> Connected { get; } = new();

    public Crs Resolve(string id) => new[] { Zone, NoWay }.FirstOrDefault(crs => crs.Id == id) ?? inner.Resolve(id);

    public Crs Connect(Crs table, Box? extent, ImmutableArray<Crs> others)
    {
        Connected.Enqueue((table.Id, extent));
        if (table.Id == NoWay.Id)
        {
            throw new MapvoltException(ErrorKind.UnknownCrs, "There is no way from 'EPSG:5257' to 'EPSG:4326'.");
        }

        var shift = extent is { } box && (box.MinX + box.MaxX) / 2 > Zone.AreaOfUse.MaxX ? "-1" : "0";
        return table.Id == Zone.Id
            ? table with
            {
                Operations = [new CrsOperation("EPSG:4326", shift, $"shift {shift}", null, 1, false, true, [])],
            }
            : inner.Connect(table, extent, others);
    }

    public Box? TransformBounds(ICpuSlot slot, Crs from, Crs to, Box box)
    {
        if (from.Id != Zone.Id && to.Id != Zone.Id)
        {
            Assert.Empty(from.Operations.Concat(to.Operations));
            return inner.TransformBounds(slot, from, to, box);
        }

        var operation = Assert.Single(from.Operations.Concat(to.Operations));
        Assert.Equal(Zone.Id, from.Id); // no extent goes into the zone
        var shift = double.Parse(operation.Definition, CultureInfo.InvariantCulture);
        double Lon(double x) => 30 + (x - 500_000) / 100_000 + shift;
        var degrees = new Box(Lon(box.MinX), box.MinY / 100_000, Lon(box.MaxX), box.MaxY / 100_000);
        var wgs84 = inner.Resolve("EPSG:4326");
        return to.Id == wgs84.Id ? degrees : inner.TransformBounds(slot, wgs84, to, degrees);
    }

    public PixelBatch ToPixels(ICpuSlot s, GeometryBatch b, Crs f, MapView v, float t, IMemoryLease m) =>
        throw new NotSupportedException();

    public int Transform(ICpuSlot slot, Crs from, Crs to, Span<double> xy) => throw new NotSupportedException();
}
