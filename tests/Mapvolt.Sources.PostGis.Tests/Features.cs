using System.Text;
using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Short ways to a page of features, to the number of features, and to their values.</summary>
internal static class Features
{
    private static readonly UTF8Encoding _utf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>The columns to write. The columns of the key come before them, as the contract says.</summary>
    public static LayerQuery Page(
        LayerDefinition layer,
        LayerFacts facts,
        string[] columns,
        int count = 1000,
        long start = 0,
        Box? box = null,
        RowFilter? filter = null
    ) =>
        new(
            Compiled(layer, facts),
            QueryPurpose.Features,
            box,
            filter,
            null,
            0,
            0,
            new PageRange(count, start, null),
            [.. facts.Key, .. columns]
        );

    public static LayerQuery Count(
        LayerDefinition layer,
        LayerFacts facts,
        Box? box = null,
        RowFilter? filter = null
    ) => new(Compiled(layer, facts), QueryPurpose.Count, box, filter, null, 0, 0, null);

    /// <summary>The style of this layer draws nothing at any scale. Features come all the same.</summary>
    private static CompiledLayer Compiled(LayerDefinition layer, LayerFacts facts) =>
        new(
            layer,
            facts,
            "digest",
            [new IsNull("no such column")],
            [Layers.Style(Layers.Rule(0, from: 1e9))],
            new LayerExtent(new Box(-180, -90, 180, 90), [])
        );

    /// <summary>One row: its values in the order of the query, and its shapes. A skipped row has no shape.</summary>
    public sealed record Row(string?[] Values, GeometryKind[] Kinds, double[] Xy);

    /// <summary>Bytes: the geometry and the values of the chunk. FirstSkipped: the place in the answer, or -1.</summary>
    public sealed record Answer(List<Row> Rows, List<(int Count, long Bytes)> Chunks, int Skipped, int FirstSkipped)
    {
        public string?[] Column(int index) => [.. Rows.Select(row => row.Values[index])];
    }

    /// <summary>Reads one query and checks what holds for every answer: numbers of the chunks, one last chunk, no block left.</summary>
    public static async Task<Answer> ReadAsync(IVectorSource source, LayerQuery query)
    {
        using var lease = new TestLease();
        var columns = query.Purpose == QueryPurpose.Count ? 1 : query.Columns.Length;
        var answer = new Answer([], [], 0, -1);
        var ended = false;
        await foreach (var chunk in source.ReadAsync([query], lease, TestContext.Current.CancellationToken))
        {
            using (chunk)
            {
                Assert.False(ended, "a chunk came after the last one");
                ended = chunk.IsLast;
                Assert.Equal((0, answer.Chunks.Count), (chunk.Layer, chunk.Sequence));
                Assert.InRange(chunk.Count, ended ? 0 : 1, 1024);

                var decoded = source.Decode(chunk, lease);
                using var batch = decoded.Batch;
                Assert.Equal(decoded.SkippedRows == 0, decoded.FirstSkipped == -1);
                if (decoded.FirstSkipped >= 0 && answer.Skipped == 0)
                {
                    answer = answer with { FirstSkipped = answer.Rows.Count + decoded.FirstSkipped };
                }

                long bytes = chunk.Data.Length;
                for (var row = 0; row < chunk.Count; row++)
                {
                    var values = new string?[columns];
                    for (var column = 0; column < columns; column++)
                    {
                        if (chunk.TryValue(row, column, out var text))
                        {
                            values[column] = _utf8.GetString(text);
                            bytes += text.Length;
                        }
                    }

                    answer.Rows.Add(ShapesOf(batch, row, values));
                }

                answer.Chunks.Add((chunk.Count, bytes));
                answer = answer with { Skipped = answer.Skipped + decoded.SkippedRows };
            }
        }

        Assert.True(ended, "no chunk was the last one");
        Assert.Equal(0, lease.Blocks);
        return answer;
    }

    private static Row ShapesOf(GeometryBatch batch, int row, string?[] values)
    {
        var kinds = new List<GeometryKind>();
        var xy = new List<double>();
        for (var shape = 0; shape < batch.FeatureCount; shape++)
        {
            if (batch.SourceRow[shape] == row)
            {
                kinds.Add(batch.Kinds[shape]);
                var (first, end) = (batch.FirstPart[shape], batch.FirstPart[shape + 1]);
                var (from, to) = (batch.FirstVertex[batch.FirstRing[first]], batch.FirstVertex[batch.FirstRing[end]]);
                xy.AddRange(batch.Xy[(2 * from)..(2 * to)]);
            }
        }

        return new Row(values, [.. kinds], [.. xy]);
    }

    /// <summary>Inspects the layer and reads one page of it.</summary>
    public static async Task<Answer> ReadAsync(
        LayerDefinition layer,
        string[] columns,
        int count = 1000,
        long start = 0,
        Box? box = null,
        RowFilter? filter = null,
        string? connection = null
    )
    {
        await using var sources = ReaderDatabase.Sources(connection: connection);
        var source = sources.Get("city");
        var facts = await source.InspectAsync(layer, TestContext.Current.CancellationToken);
        return await ReadAsync(source, Page(layer, facts, columns, count, start, box, filter));
    }

    /// <summary>The number of features, as the database counts them.</summary>
    public static async Task<string?> CountAsync(LayerDefinition layer, Box? box = null, RowFilter? filter = null)
    {
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var facts = await source.InspectAsync(layer, TestContext.Current.CancellationToken);
        var answer = await ReadAsync(source, Count(layer, facts, box, filter));
        return Assert.Single(Assert.Single(answer.Rows).Values);
    }
}
