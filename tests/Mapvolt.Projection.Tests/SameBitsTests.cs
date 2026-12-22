using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Projection.Tests;

/// <summary>
/// A change to the loop must not change a picture, not even in the last bit. The other tests allow a small
/// distance or compare two results of the same code, so they would not notice.
/// </summary>
public sealed class SameBitsTests : IDisposable
{
    private const string Metres = "EPSG:3857";
    private const string Degrees = "EPSG:4326";

    private readonly ClosedFormProjection _projection = new();
    private readonly TestSlot _slot = new();
    private readonly TestLease _lease = new();

    public void Dispose() => _lease.Dispose();

    /// <summary>
    /// Hashes of the result, taken on 22 December 2026 from the code that had one function per axis.
    /// The last bit of a tangent differs between C libraries. That is far below the steps of a picture at this
    /// scale, but not below the last bit of an area or a length. So these two are part of the hash only when both
    /// systems are the same.
    /// If one fails, draw the same shapes with the last good commit and compare the arrays, FirstVertex and Xy first.
    /// </summary>
    [Theory]
    [InlineData(Metres, Metres, 0f, "61D0261AC05328E2")]
    [InlineData(Metres, Metres, 0.25f, "C1386B6F61A30270")]
    [InlineData(Degrees, Metres, 0f, "A96FE4072EA07777")]
    [InlineData(Degrees, Metres, 0.25f, "9E309DA21EA5AC31")]
    [InlineData(Metres, Degrees, 0f, "204C19584D8EB853")]
    [InlineData(Metres, Degrees, 0.25f, "63B65E075E090034")]
    [InlineData(Degrees, Degrees, 0f, "61D0261AC05328E2")]
    [InlineData(Degrees, Degrees, 0.25f, "C1386B6F61A30270")]
    public void The_result_is_the_same_as_when_it_was_recorded(string from, string to, float thinning, string expected)
    {
        var view = new MapView(_projection.Resolve(to), Area(to), new PixelSize(1000, 500));
        using var pixels = _projection.ToPixels(
            _slot,
            Shapes(Area(from)),
            _projection.Resolve(from),
            view,
            thinning,
            _lease
        );

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(MemoryMarshal.AsBytes(pixels.Kinds));
        hash.AppendData(MemoryMarshal.AsBytes(pixels.FirstPart));
        hash.AppendData(MemoryMarshal.AsBytes(pixels.FirstRing));
        hash.AppendData(MemoryMarshal.AsBytes(pixels.FirstVertex));
        hash.AppendData(MemoryMarshal.AsBytes(pixels.Xy));
        foreach (var measure in pixels.Measures)
        {
            var kept = from == to ? measure : measure with { Area = 0, Length = 0 };
            hash.AppendData(MemoryMarshal.AsBytes(new ReadOnlySpan<ShapeMeasure>(in kept)));
        }

        Assert.Equal(expected, Convert.ToHexString(hash.GetHashAndReset())[..16]);
    }

    /// <summary>
    /// The picture is so small that two neighbouring doubles lie about a pixel apart. A formula that is wrong in
    /// its last bit then moves a point. The expected numbers use the same C library, so they hold everywhere.
    /// </summary>
    [Theory]
    [InlineData(Metres, Metres)]
    [InlineData(Degrees, Metres)]
    [InlineData(Metres, Degrees)]
    [InlineData(Degrees, Degrees)]
    public void The_last_bit_of_a_coordinate_reaches_the_picture(string from, string to)
    {
        var random = new Numbers(41);
        var area = Area(from);
        var line = new double[2 * 500];
        for (var i = 0; i < line.Length; i += 2)
        {
            line[i] = area.MinX + (random.Below(1000) * Gap(area.MinX));
            line[i + 1] = area.MinY + (random.Below(1000) * Gap(area.MinY));
        }

        var (left, bottom) = Expected(from, to, area.MinX, area.MinY);
        var box = new Box(left, bottom, left + (1024 * Gap(left)), bottom + (1024 * Gap(bottom)));
        using var pixels = _projection.ToPixels(
            _slot,
            new TestBatch().Add(GeometryKind.Line, [line]),
            _projection.Resolve(from),
            new MapView(_projection.Resolve(to), box, new PixelSize(1024, 1024)),
            thinning: 0,
            _lease
        );

        double scaleX = 1024 / (box.MaxX - box.MinX),
            scaleY = -1024 / (box.MaxY - box.MinY);
        Assert.Equal(line.Length, pixels.Xy.Length);
        for (var i = 0; i < line.Length; i += 2)
        {
            var (x, y) = Expected(from, to, line[i], line[i + 1]);
            Assert.Equal(Math.Round(((x * scaleX) - (box.MinX * scaleX)) * 256) / 256, pixels.Xy[i]);
            Assert.Equal(Math.Round(((y * scaleY) - (box.MaxY * scaleY)) * 256) / 256, pixels.Xy[i + 1]);
        }
    }

    /// <summary>The formulas of the module once more, in plain form.</summary>
    private static (double X, double Y) Expected(string from, string to, double x, double y)
    {
        const double radius = 6378137.0;
        const double metresPerDegree = radius * Math.PI / 180.0;
        return (from, to) switch
        {
            (Degrees, Metres) => (x * metresPerDegree, radius * Math.Asinh(Math.Tan(y * (Math.PI / 180.0)))),
            (Metres, Degrees) => (x / metresPerDegree, Math.Atan(Math.Sinh(y / radius)) * (180.0 / Math.PI)),
            _ => (x, y),
        };
    }

    private static double Gap(double value) => Math.BitIncrement(value) - value;

    /// <summary>About the same place in both systems.</summary>
    private static Box Area(string id) =>
        id == Degrees ? new Box(28, 41, 29, 41.5) : new Box(3_117_000, 5_012_000, 3_228_000, 5_086_000);

    /// <summary>
    /// Points, open and closed lines, rings with a hole and shapes of several parts. Every fifth is so small that
    /// thinning must restore it. Some have an empty ring, and some a vertex that is not a number.
    /// </summary>
    private static TestBatch Shapes(Box area)
    {
        var random = new Numbers(29);
        double pixelX = (area.MaxX - area.MinX) / 1000,
            pixelY = (area.MaxY - area.MinY) / 500;
        var batch = new TestBatch();
        for (var i = 0; i < 400; i++)
        {
            var step = i % 5 == 0 ? 0.05 : 2;
            var walks = new double[2][];
            for (var walk = 0; walk < 2; walk++)
            {
                double x = area.MinX + (random.Fraction() * 1000 * pixelX),
                    y = area.MinY + (random.Fraction() * 500 * pixelY);
                walks[walk] = new double[2 * (3 + random.Below(37))];
                for (var at = 0; at < walks[walk].Length; at += 2)
                {
                    walks[walk][at] = x += (random.Fraction() - 0.5) * step * pixelX;
                    walks[walk][at + 1] = y += (random.Fraction() - 0.5) * step * pixelY;
                }
            }

            double[][] closed = [.. walks.Select(walk => (double[])[.. walk, walk[0], walk[1]])];
            if (i % 41 == 0)
            {
                closed[1][3] = double.NaN;
            }

            _ = (i % 7) switch
            {
                0 => batch.Add(GeometryKind.Point, walks),
                1 => batch.Add(GeometryKind.Line, walks),
                2 => batch.Add(GeometryKind.Line, closed),
                3 => batch.Add(GeometryKind.Polygon, closed),
                4 => batch.Add(GeometryKind.Line, [walks[0]], [closed[1]]),
                5 => batch.Add(GeometryKind.Polygon, [closed[0]], [closed[1], []]),
                _ => batch.Add(GeometryKind.Polygon, [closed[0], []], closed, [closed[1]]),
            };
        }

        return batch.Add(GeometryKind.Empty);
    }

    /// <summary>SplitMix64. The numbers of <see cref="Random"/> may change with a new version of .NET.</summary>
    private sealed class Numbers(ulong state)
    {
        public int Below(int limit) => (int)(Next() % (ulong)limit);

        public double Fraction() => (Next() >> 11) * (1.0 / (1UL << 53));

        private ulong Next()
        {
            var z = state += 0x9E3779B97F4A7C15;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
            return z ^ (z >> 31);
        }
    }
}
