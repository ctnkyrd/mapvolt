using System.Collections.Frozen;
using System.Collections.Immutable;
using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Short ways to a layer, a query and its rows.</summary>
internal static class Layers
{
    public static readonly Box Everything = new(-1e9, -1e9, 1e9, 1e9);

    public static LayerDefinition Layer(
        string table,
        string? geometry = null,
        int? srid = null,
        string[]? key = null,
        RowFilter? filter = null,
        Box? extent = null,
        string[]? properties = null
    ) =>
        new(
            "layer",
            "Layer",
            "",
            "city",
            table,
            geometry,
            srid,
            [.. key ?? []],
            filter,
            extent,
            LayerServices.Wms | LayerServices.Wfs,
            properties is null ? null : [.. properties],
            null,
            OverviewMode.Auto,
            null,
            FrozenDictionary<string, LayerRights>.Empty // a source learns nothing about access
        );

    public static CompiledRule Rule(int condition = -1, double from = 0, double to = double.PositiveInfinity) =>
        new(condition, from, to, new Rgba(1, 2, 3, 255), null, null);

    public static CompiledStyle Style(params CompiledRule[] rules) => new("default", 1, [.. rules]);

    public static LayerQuery Query(
        LayerDefinition layer,
        LayerFacts facts,
        Box? box = null,
        double tolerance = 0.005,
        RowFilter[]? conditions = null,
        CompiledStyle? style = null,
        double scale = 1000
    ) =>
        new(
            new CompiledLayer(
                layer,
                facts,
                "digest",
                conditions?.ToImmutableArray() ?? [],
                [style ?? Style(Rule())],
                new LayerExtent(new Box(-180, -90, 180, 90), [])
            ),
            QueryPurpose.Map,
            box,
            null,
            style ?? Style(Rule()),
            scale,
            tolerance,
            null
        );

    /// <summary>A decoded row, copied out of the batch.</summary>
    public sealed record Shape(int Layer, int Rule, UInt128 Key, GeometryKind Kind, double[][][] Parts);

    public sealed record Answer(
        List<Shape> Shapes,
        int Rows,
        int Skipped,
        List<(int Layer, int Sequence, int Count, bool IsLast)> Chunks
    );

    public static async Task<Answer> ReadAsync(
        IVectorSource source,
        IReadOnlyList<LayerQuery> queries,
        TestLease? lease = null,
        CancellationToken ct = default
    )
    {
        using var own = new TestLease();
        var memory = lease ?? own;
        var answer = new Answer([], 0, 0, []);
        await foreach (var chunk in source.ReadAsync(queries, memory, ct))
        {
            using (chunk)
            {
                var result = source.Decode(chunk, memory);
                using var batch = result.Batch;
                answer.Shapes.AddRange(Copy(chunk, batch));
                answer.Chunks.Add((chunk.Layer, chunk.Sequence, chunk.Count, chunk.IsLast));
                answer = answer with
                {
                    Rows = answer.Rows + chunk.Count,
                    Skipped = answer.Skipped + result.SkippedRows,
                };
            }
        }

        return answer;
    }

    public static async Task<Answer> ReadAsync(
        LayerDefinition layer,
        GeometryEncoding transfer = GeometryEncoding.Twkb,
        Box? box = null,
        double tolerance = 0.005,
        RowFilter[]? conditions = null,
        CompiledStyle? style = null,
        double scale = 1000
    )
    {
        await using var sources = ReaderDatabase.Sources(transfer);
        var source = sources.Get("city");
        var facts = await source.InspectAsync(layer, TestContext.Current.CancellationToken);
        return await ReadAsync(source, [Query(layer, facts, box, tolerance, conditions, style, scale)]);
    }

    public static IEnumerable<Shape> Copy(RawChunk chunk, GeometryBatch batch)
    {
        var shapes = new List<Shape>();
        for (var f = 0; f < batch.FeatureCount; f++)
        {
            var parts = new double[batch.FirstPart[f + 1] - batch.FirstPart[f]][][];
            for (var p = 0; p < parts.Length; p++)
            {
                var part = batch.FirstPart[f] + p;
                parts[p] = new double[batch.FirstRing[part + 1] - batch.FirstRing[part]][];
                for (var r = 0; r < parts[p].Length; r++)
                {
                    var ring = batch.FirstRing[part] + r;
                    parts[p][r] = batch.Xy[(2 * batch.FirstVertex[ring])..(2 * batch.FirstVertex[ring + 1])].ToArray();
                }
            }

            shapes.Add(new Shape(chunk.Layer, batch.Rules[f], chunk.Keys[batch.SourceRow[f]], batch.Kinds[f], parts));
        }

        return shapes;
    }

    /// <summary>The value of an integer key.</summary>
    public static long Id(this Shape shape) => (long)((ulong)(shape.Key >> 64) ^ (1UL << 63));

    public static long[] Ids(this Answer answer) => [.. answer.Shapes.Select(Id).Distinct().Order()];
}
