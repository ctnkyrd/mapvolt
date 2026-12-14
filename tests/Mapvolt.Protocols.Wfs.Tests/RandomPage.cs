using System.Globalization;
using System.Text;
using System.Text.Json;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Pages with foreign names, keys, texts and shapes for both writers, always the same ones for a seed.</summary>
internal static class RandomPage
{
    private const string LayerStart = "abcxyzABCXYZ_";
    private const string LayerRest = LayerStart + "0123456789-";

    /// <summary>Every column is a text, a number or JSON. Keys differ, as a unique index makes sure.</summary>
    public static Page Make(Random random)
    {
        string[] names = [.. Distinct(random.Next(6), () => RandomText.Name(random))];
        var columns = names.Select(name => new AttributeColumn(name, Pick(random, _types))).ToArray();
        string[] keyColumns = [.. Enumerable.Range(0, random.Next(1, 4)).Select(i => $"k{i}")];
        var keys = Distinct(random.Next(6), () =>
            string.Join('\0', keyColumns.Select(_ => random.Next(8) == 0 ? "" : RandomText.Name(random)))
        );
        var rows = keys.Select(key => new Row(
            [
                .. key.Split('\0').Select(Encoding.UTF8.GetBytes),
                .. columns.Select(column => random.Next(5) == 0 ? null : Value(random, column.Type)),
            ],
            Shapes(random)
        ));
        var layer =
            $"{Pick(random, LayerStart)}{string.Concat(Enumerable.Range(0, random.Next(5)).Select(_ => Pick(random, LayerRest)))}";
        var answer = random.Next(2) == 0 ? GeometryPages.Wgs84 : GeometryPages.Mercator;
        return Page.Of(
            layer,
            answer.Crs, // the numbers stay as they are
            answer,
            keyColumns,
            columns,
            [.. rows],
            multi: random.Next(2) == 0,
            geometry: "the geom"
        );
    }

    private static readonly AttributeType[] _types =
    [
        AttributeType.Text,
        AttributeType.Text,
        AttributeType.Double,
        AttributeType.Json,
    ];

    /// <summary>Broken UTF-8 may become one U+FFFD or several, so a run of them counts as one.</summary>
    public static string Merge(string text)
    {
        var merged = new StringBuilder();
        foreach (var c in text)
        {
            if (c != 0xFFFD || merged.Length == 0 || merged[^1] != c)
            {
                merged.Append(c);
            }
        }
        return merged.ToString();
    }

    /// <summary>The numbers of a row in the order of its shapes, with the axes of the answer.</summary>
    public static double[] Numbers(Row row, bool northFirst) =>
        [
            .. row
                .Shapes.SelectMany(shape => shape.Parts)
                .SelectMany(part => part)
                .SelectMany(ring => ring.Chunk(2))
                .SelectMany(at => northFirst ? at.Reverse() : at),
        ];

    private static byte[] Value(Random random, AttributeType type)
    {
        switch (type)
        {
            case AttributeType.Double:
                var number = (random.NextDouble() - 0.5) * Math.Pow(10, random.Next(-30, 30));
                return Encoding.UTF8.GetBytes(number.ToString("R", CultureInfo.InvariantCulture));
            case AttributeType.Json:
                return JsonSerializer.SerializeToUtf8Bytes(
                    new Dictionary<string, object?>
                    {
                        [RandomText.Name(random)] = RandomText.Name(random),
                        ["n"] = 1.5,
                    },
                    _indented
                );
            default:
                var bytes = new byte[random.Next(12)];
                random.NextBytes(bytes);
                return [.. bytes, .. Encoding.UTF8.GetBytes(RandomText.Name(random))];
        }
    }

    private static readonly JsonSerializerOptions _indented = new() { WriteIndented = true };

    /// <summary>Nothing, or up to three kinds in the order of the decoder.</summary>
    private static Shape[] Shapes(Random random)
    {
        var kinds = random.Next(8);
        return
        [
            .. new[] { GeometryKind.Point, GeometryKind.Line, GeometryKind.Polygon }
                .Where((_, i) => (kinds & (1 << i)) != 0)
                .Select(kind => new Shape(
                    kind,
                    [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => Part(random, kind))]
                )),
        ];
    }

    private static double[][] Part(Random random, GeometryKind kind) =>
        [
            .. Enumerable
                .Range(0, kind == GeometryKind.Polygon ? random.Next(1, 4) : 1)
                .Select(_ =>
                    Ring(random, kind == GeometryKind.Point ? 1 : random.Next(2, 6), kind == GeometryKind.Polygon)
                ),
        ];

    private static double[] Ring(Random random, int points, bool closed)
    {
        double[] ring =
        [
            .. Enumerable
                .Range(0, points * 2)
                .Select(_ => Math.Round((random.NextDouble() - 0.5) * 2e9, random.Next(16))),
        ];
        return closed ? [.. ring, .. ring[..2]] : ring;
    }

    private static HashSet<string> Distinct(int count, Func<string> make)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        while (found.Count < count)
        {
            found.Add(make());
        }
        return found;
    }

    private static T Pick<T>(Random random, IReadOnlyList<T> items) => items[random.Next(items.Count)];

    private static char Pick(Random random, string items) => items[random.Next(items.Length)];
}
