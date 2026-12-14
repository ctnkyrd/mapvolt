using System.Globalization;
using System.Text;
using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>100,000 random geometries of all types, compared with what PostGIS writes as text.</summary>
public sealed class RandomGeometryTests(ITestOutputHelper output)
{
    private const int Count = 100_000;

    [Fact]
    public async Task WKB_matches_the_text_of_PostGIS_bit_for_bit_and_TWKB_within_half_a_unit()
    {
        TestDatabase.ConnectionString();
        await CreateAsync();
        var texts = await ReaderDatabase.ListAsync<string>(
            "SELECT ST_AsText(ST_Force2D(geom), 25) FROM reader_tests.random ORDER BY id"
        );
        Assert.Equal(Count, texts.Count);
        var expected = texts.ConvertAll(Wkt.Read);
        var layer = Layers.Layer("reader_tests.random");

        var wkb = await Layers.ReadAsync(layer, GeometryEncoding.Wkb);
        var vertices = Compare(expected, wkb, 0);
        output.WriteLine($"WKB: {wkb.Rows} rows, {vertices} vertices, all bits equal");

        foreach (var digits in new[] { 7, 5, 2, 0, -1, -3 })
        {
            // PostGIS keeps the factor for negative digits as a 32 bit number: 2^-24 of 20,000 km more.
            var half = (0.5 * Math.Pow(10, -digits)) + (digits < 0 ? 20037508.4 * Math.Pow(2, -24) : 0);
            var twkb = await Layers.ReadAsync(layer, GeometryEncoding.Twkb, tolerance: half);
            output.WriteLine($"TWKB with {digits} digits: {Compare(expected, twkb, half)} vertices within {half}");
        }
    }

    private static long Compare(
        List<Dictionary<GeometryKind, List<double[][]>>> expected,
        Layers.Answer answer,
        double half
    )
    {
        Assert.Equal(Count, answer.Rows);
        Assert.Equal(0, answer.Skipped);
        var seen = new bool[Count];
        var vertices = 0L;
        foreach (var group in answer.Shapes.GroupBy(Layers.Id))
        {
            var row = expected[(int)group.Key - 1];
            seen[(int)group.Key - 1] = true;
            Assert.Equal(
                row.Count == 0 ? [GeometryKind.Empty] : row.Keys.Order(),
                group.Select(shape => shape.Kind).Order()
            );
            foreach (var shape in group.Where(shape => shape.Kind != GeometryKind.Empty))
            {
                var parts = row[shape.Kind];
                Assert.Equal(parts.Count, shape.Parts.Length);
                for (var p = 0; p < parts.Count; p++)
                {
                    Assert.Equal(parts[p].Length, shape.Parts[p].Length);
                    for (var r = 0; r < parts[p].Length; r++)
                    {
                        var (wanted, found) = (parts[p][r], shape.Parts[p][r]);
                        vertices += found.Length / 2;
                        var same =
                            Same(wanted, found, half)
                            || (shape.Kind == GeometryKind.Polygon && Same(Reverse(wanted), found, half));
                        Assert.True(
                            same,
                            $"row {group.Key}, {shape.Kind} part {p} ring {r} differs: {string.Join(" ", wanted)} but {string.Join(" ", found)}"
                        );
                        if (shape.Kind == GeometryKind.Polygon)
                        {
                            Assert.True(
                                r == 0 ? Area(found) >= 0 : Area(found) <= 0,
                                $"row {group.Key}: ring {r} is not turned"
                            );
                        }
                    }
                }
            }
        }

        Assert.DoesNotContain(false, seen);
        return vertices;
    }

    /// <summary>
    /// Every vertex must lie within half a unit. PostGIS drops a vertex that rounds to the same place as the one
    /// before, so several vertices of the table may belong to one that was read, but never the other way round.
    /// </summary>
    private static bool Same(double[] wanted, double[] found, double half)
    {
        if (half == 0)
        {
            return wanted
                .Select(BitConverter.DoubleToInt64Bits)
                .SequenceEqual(found.Select(BitConverter.DoubleToInt64Bits));
        }

        // Plus two steps of a double at this size: at 2e7 with 7 digits they are a tenth of the half unit.
        bool Close(double a, double b) =>
            Math.Abs(a - b) <= half + (2 * Math.BitIncrement(Math.Abs(a)) - (2 * Math.Abs(a)));
        bool Near(int w, int f) => Close(wanted[w], found[f]) && Close(wanted[w + 1], found[f + 1]);

        // Which vertex that was read can stand for the current one: the same as before or the next.
        var (now, next) = (new bool[found.Length / 2], new bool[found.Length / 2]);
        now[0] = Near(0, 0);
        for (var w = 2; w < wanted.Length; w += 2)
        {
            for (var f = 0; f < now.Length; f++)
            {
                next[f] = (now[f] || (f > 0 && now[f - 1])) && Near(w, 2 * f);
            }

            (now, next) = (next, now);
        }

        return now[^1];
    }

    private static double[] Reverse(double[] ring)
    {
        var turned = new double[ring.Length];
        for (var i = 0; i < ring.Length; i += 2)
        {
            (turned[ring.Length - 2 - i], turned[ring.Length - 1 - i]) = (ring[i], ring[i + 1]);
        }

        return turned;
    }

    private static double Area(double[] ring)
    {
        var sum = 0.0;
        for (var i = 2; i < ring.Length; i += 2)
        {
            sum +=
                ((ring[i - 2] - ring[0]) * (ring[i + 1] - ring[1])) - ((ring[i] - ring[0]) * (ring[i - 1] - ring[1]));
        }

        return sum;
    }

    private static async Task CreateAsync()
    {
        await ReaderDatabase.RunAsync(
            "DROP TABLE IF EXISTS reader_tests.random; CREATE TABLE reader_tests.random (id int PRIMARY KEY, geom geometry)"
        );
        var random = new Random(20261213);
        await using var connection = new Npgsql.NpgsqlConnection(TestDatabase.ConnectionString());
        await connection.OpenAsync();
        await using (var copy = await connection.BeginTextImportAsync("COPY reader_tests.random FROM STDIN"))
        {
            for (var id = 1; id <= Count; id++)
            {
                var text = new StringBuilder();
                Write(text, random, 1 + random.Next(7), 0, new Pen(random));
                await copy.WriteAsync($"{id}\tSRID=3857;{text}\n");
            }
        }

        await ReaderDatabase.RunAsync("ANALYZE reader_tests.random");
    }

    /// <summary>One geometry keeps its dimension and its neighbourhood.</summary>
    private sealed class Pen(Random random)
    {
        private readonly double _size = random.Next(4) switch
        {
            0 => 1e-4,
            1 => 1,
            2 => 50,
            _ => 1e6,
        };
        private readonly double _x = (random.NextDouble() - 0.5) * (random.Next(2) == 0 ? 360 : 4e7);
        private readonly double _y = (random.NextDouble() - 0.5) * (random.Next(2) == 0 ? 180 : 4e7);
        private string? _last;

        public string Dimension { get; } =
            random.Next(8) switch
            {
                0 => " Z",
                1 => " M",
                2 => " ZM",
                _ => "",
            };

        public string Point()
        {
            if (_last is not null && random.Next(20) == 0)
            {
                return _last; // the same point twice
            }

            string Number(double middle) =>
                (middle + ((random.NextDouble() - 0.5) * _size)).ToString("R", CultureInfo.InvariantCulture);
            var text = $"{Number(_x)} {Number(_y)}";
            for (var i = 1; i < Dimension.Length; i++)
            {
                text += " " + random.Next(1000).ToString(CultureInfo.InvariantCulture);
            }

            return _last = text;
        }
    }

    private static void Write(StringBuilder text, Random random, int type, int depth, Pen pen)
    {
        text.Append(
            new[]
            {
                "",
                "POINT",
                "LINESTRING",
                "POLYGON",
                "MULTIPOINT",
                "MULTILINESTRING",
                "MULTIPOLYGON",
                "GEOMETRYCOLLECTION",
            }[type]
        );
        text.Append(pen.Dimension);
        if (random.Next(40) == 0)
        {
            text.Append(" EMPTY");
            return;
        }

        switch (type)
        {
            case 1:
                text.Append('(').Append(pen.Point()).Append(')');
                break;
            case 2:
                Line(text, random, pen);
                break;
            case 3:
                Polygon(text, random, pen);
                break;
            default:
                var count = random.Next(1, 5);
                for (var i = 0; i < count; i++)
                {
                    text.Append(i == 0 ? '(' : ',');
                    if (type < 7 && pen.Dimension.Length == 0 && random.Next(30) == 0)
                    {
                        text.Append("EMPTY");
                    }
                    else if (type == 4)
                    {
                        text.Append('(').Append(pen.Point()).Append(')');
                    }
                    else if (type == 5)
                    {
                        Line(text, random, pen);
                    }
                    else if (type == 6)
                    {
                        Polygon(text, random, pen);
                    }
                    else
                    {
                        Write(text, random, 1 + random.Next(depth < 3 ? 7 : 6), depth + 1, pen);
                    }
                }

                text.Append(')');
                break;
        }
    }

    private static void Line(StringBuilder text, Random random, Pen pen) =>
        text.Append('(')
            .AppendJoin(
                ',',
                Enumerable.Range(0, random.Next(2, random.Next(10) == 0 ? 300 : 12)).Select(_ => pen.Point())
            )
            .Append(')');

    private static void Polygon(StringBuilder text, Random random, Pen pen)
    {
        var rings = random.Next(3) == 0 ? random.Next(2, 5) : 1;
        for (var r = 0; r < rings; r++)
        {
            var first = pen.Point();
            text.Append(r == 0 ? "((" : ",(")
                .Append(first)
                .Append(',')
                .AppendJoin(',', Enumerable.Range(0, random.Next(2, 12)).Select(_ => pen.Point()))
                .Append(',')
                .Append(first)
                .Append(')');
        }

        text.Append(')');
    }
}
