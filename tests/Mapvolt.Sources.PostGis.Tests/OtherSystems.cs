using System.Collections.Immutable;
using Mapvolt.Core;
using Mapvolt.Projection;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The server's own systems and a few more. A source only asks which systems there are, so nothing is transformed. The
/// real <c>spatial_ref_sys</c> has all of them as EPSG codes, but 102100 as one of ESRI.
/// </summary>
internal sealed class OtherSystems : IProjection
{
    /// <summary>One zone, 3 degrees wide.</summary>
    public static readonly Crs Zone = new("EPSG:5254", true, false, 1, new Box(350_000, 3_600_000, 650_000, 4_300_000));

    private static readonly Crs[] _more =
    [
        Zone,
        Zone with
        {
            Id = "EPSG:102100",
        },
        new("EPSG:4230", true, true, Math.PI / 180, new Box(25, 34, 45, 43)),
    ];

    private readonly ClosedFormProjection _own = new();

    public Crs Resolve(string id) => _more.FirstOrDefault(crs => crs.Id == id) ?? _own.Resolve(id);

    public Crs Connect(Crs table, Box? extent, ImmutableArray<Crs> others) => throw new NotSupportedException();

    public PixelBatch ToPixels(ICpuSlot s, GeometryBatch b, Crs f, MapView v, float t, IMemoryLease m) =>
        throw new NotSupportedException();

    public Box? TransformBounds(ICpuSlot slot, Crs from, Crs to, Box box) => throw new NotSupportedException();

    public int Transform(ICpuSlot slot, Crs from, Crs to, Span<double> xy) => throw new NotSupportedException();
}
