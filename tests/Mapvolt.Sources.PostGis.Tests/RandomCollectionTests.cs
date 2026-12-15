using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Collections of every kind of shape, nested and with empty parts. The test writes them, so it knows what is in them:
/// a row arrives with all its parts, or it is counted as skipped.
/// </summary>
public sealed class RandomCollectionTests
{
    private const int Rows = 600;

    private sealed class Content
    {
        public int Points { get; set; }
        public int Lines { get; set; }
        public int Polygons { get; set; }
        public bool HasSurface { get; set; }

        public string Text => HasSurface ? "skipped" : $"{Points} points, {Lines} lines, {Polygons} polygons";
    }

    private static string Collection(Random random, Content content, string z, int depth)
    {
        var parts = new string[random.Next(1, 5)];
        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] =
                depth > 0 && random.Next(3) == 0
                    ? Collection(random, content, z, depth - 1)
                    : Shape(random, content, z);
        }

        return $"GEOMETRYCOLLECTION{z}({string.Join(", ", parts)})";
    }

    private static string Shape(Random random, Content content, string z)
    {
        var (x, y) = (random.Next(-100, 100), random.Next(-100, 100));
        string At(int right, int up) => $"{x + right} {y + up}{(z.Length > 0 ? " 7" : "")}";
        var line = $"({At(0, 0)}, {At(5, 0)})";
        var arc = $"({At(0, 0)}, {At(1, 1)}, {At(2, 0)})";
        var ring = $"({At(0, 0)}, {At(1, 1)}, {At(1, 0)}, {At(0, 0)})";
        string Holds(int points, int lines, int polygons, string text)
        {
            (content.Points, content.Lines, content.Polygons) = (
                content.Points + points,
                content.Lines + lines,
                content.Polygons + polygons
            );
            return text;
        }

        string Surface(string text)
        {
            content.HasSurface = true;
            return text;
        }

        string[] empty =
        [
            "POINT",
            "LINESTRING",
            "POLYGON",
            "GEOMETRYCOLLECTION",
            "TIN",
            "TRIANGLE",
            "POLYHEDRALSURFACE",
        ];
        return random.Next(40) switch
        {
            0 => Surface($"TIN{z}(({ring}))"),
            1 => Surface($"TRIANGLE{z}({ring})"),
            < 6 => $"{empty[random.Next(empty.Length)]}{z} EMPTY",
            < 10 => Holds(2, 0, 0, $"MULTIPOINT{z}({At(0, 0)}, {At(3, 4)})"),
            < 13 => Holds(0, 1, 0, $"LINESTRING{z}{line}"),
            < 16 => Holds(0, 2, 0, $"MULTILINESTRING{z}({line}, {line})"),
            < 18 => Holds(0, 1, 0, $"CIRCULARSTRING{z}{arc}"),
            < 20 => Holds(0, 1, 0, $"COMPOUNDCURVE{z}({line})"),
            < 22 => Holds(0, 2, 0, $"MULTICURVE{z}({line}, CIRCULARSTRING{z}{arc})"),
            < 25 => Holds(0, 0, 1, $"POLYGON{z}({ring})"),
            < 27 => Holds(0, 0, 2, $"MULTIPOLYGON{z}(({ring}), ({ring}))"),
            < 29 => Holds(0, 0, 1, $"CURVEPOLYGON{z}({ring})"),
            < 31 => Holds(0, 0, 2, $"MULTISURFACE{z}(({ring}), CURVEPOLYGON{z}({ring}))"),
            < 34 => Holds(0, 0, 2, $"POLYHEDRALSURFACE{z}(({ring}), ({ring}))"),
            _ => Holds(1, 0, 0, $"POINT{z}({At(0, 0)})"),
        };
    }

    [Theory]
    [InlineData("geometry(Geometry, 3857)", "")]
    [InlineData("geometry(GeometryCollection, 3857)", "")]
    [InlineData("geometry(GeometryCollectionZ, 3857)", " Z")]
    public async Task A_collection_comes_whole_or_not_at_all(string type, string z)
    {
        TestDatabase.ConnectionString();
        var random = new Random(20261214);
        var expected = new string[Rows];
        var values = new string[Rows];
        for (var i = 0; i < Rows; i++)
        {
            var content = new Content();
            values[i] = $"({i}, 'SRID=3857;{Collection(random, content, z, depth: 3)}')";
            expected[i] = $"{i}: {content.Text}";
        }

        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.collections;
            CREATE TABLE reader_tests.collections (id int PRIMARY KEY, geom {type});
            INSERT INTO reader_tests.collections VALUES {string.Join(", ", values)};
            """
        );
        var layer = Layers.Layer("reader_tests.collections");
        var surfaces = expected.Count(text => text.EndsWith("skipped", StringComparison.Ordinal));
        Assert.InRange(surfaces, 30, Rows / 2);

        Assert.Equal(expected, await ReadFeaturesAsync(layer));
        foreach (var transfer in new[] { GeometryEncoding.Twkb, GeometryEncoding.Wkb })
        {
            var map = await Layers.ReadAsync(layer, transfer); // without a box, which would leave out the empty ones
            Assert.Equal((Rows, surfaces), (map.Rows, map.Skipped));
            var parts = map.Shapes.ToLookup(shape => shape.Id(), shape => (shape.Kind, shape.Parts.Length));
            // On a map a row without shapes is either empty or skipped, and the number of skipped ones is right.
            Assert.Equal(
                expected.Select(text =>
                    text.Replace("skipped", "0 points, 0 lines, 0 polygons", StringComparison.Ordinal)
                ),
                Enumerable.Range(0, Rows).Select(id => $"{id}: {TextOf(parts[id])}")
            );
        }
    }

    private static async Task<string[]> ReadFeaturesAsync(LayerDefinition layer)
    {
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var facts = await source.InspectAsync(layer, TestContext.Current.CancellationToken);
        using var lease = new TestLease();
        var found = new List<string>();
        await foreach (
            var chunk in source.ReadAsync(
                [Features.Page(layer, facts, [])],
                lease,
                TestContext.Current.CancellationToken
            )
        )
        {
            using (chunk)
            {
                using var batch = source.Decode(chunk, lease).Batch;
                var shapes = new List<(int Row, GeometryKind Kind, int Parts)>();
                for (var shape = 0; shape < batch.FeatureCount; shape++)
                {
                    var parts = batch.FirstPart[shape + 1] - batch.FirstPart[shape];
                    shapes.Add((batch.SourceRow[shape], batch.Kinds[shape], parts));
                }

                // A row without a shape is a skipped one. An empty collection has a shape of the kind Empty.
                var rows = shapes.ToLookup(shape => shape.Row, shape => (shape.Kind, shape.Parts));
                for (var row = 0; row < chunk.Count; row++)
                {
                    found.Add($"{found.Count}: {(rows[row].Any() ? TextOf(rows[row]) : "skipped")}");
                }
            }
        }

        return [.. found];
    }

    private static string TextOf(IEnumerable<(GeometryKind Kind, int Parts)> shapes)
    {
        var parts = shapes.ToLookup(shape => shape.Kind, shape => shape.Parts);
        return $"{parts[GeometryKind.Point].Sum()} points, {parts[GeometryKind.Line].Sum()} lines, {parts[GeometryKind.Polygon].Sum()} polygons";
    }
}
