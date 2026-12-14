using System.Buffers;
using System.Runtime.InteropServices;
using Mapvolt.Core;
using static Mapvolt.Engine.Tests.Pages;

namespace Mapvolt.Engine.Tests;

/// <summary>What a page holds, what the source is asked for, and what the writer is given.</summary>
public sealed class FeaturePageTests
{
    public static readonly MatrixTheoryData<int, int, bool> Tables = new(
        [0, 1, 4, 5, 9],
        [1, 3, 4, 5, 1_024],
        [false, true]
    );

    private static string Text(int returned, bool more)
    {
        var rows = string.Concat(Enumerable.Range(1, returned).Select(key => $"{key}\n"));
        return $"head {returned} {more}\n{rows}end {more}\n";
    }

    /// <summary>With chunks of 4 the extra row stands alone in its chunk, with 5 it is the last one of a chunk.</summary>
    [Theory]
    [MemberData(nameof(Tables))]
    public async Task A_page_has_its_rows_and_knows_whether_more_match(int table, int chunk, bool endsEmpty)
    {
        const int Count = 4;
        using var pages = new Pages();
        pages.Source["a"] = Points(table);
        pages.Source.ChunkRows = chunk;
        pages.Source.EndsEmpty = endsEmpty;
        var writer = new PageWriter();

        var page = await pages.ReadAsync(Request(Count), writer);

        var returned = Math.Min(table, Count);
        Assert.Equal((returned, table > Count, "test/page"), (page.Returned, page.More, page.ContentType));
        Assert.Equal(Text(returned, table > Count), await TextAsync(page)); // the head was written last and comes first
        Assert.Equal(["end", "head"], writer.Calls[^2..]);
        Assert.Equal(returned, writer.Calls[..^2].Sum(int.Parse));
        Assert.DoesNotContain("0", writer.Calls);
        Assert.Equal(returned, writer.Shapes.Count);
        pages.World.AssertIdle();
    }

    [Fact]
    public async Task A_page_of_whole_chunks_is_as_good_as_any_other()
    {
        using var pages = new Pages();
        pages.Source["a"] = Points(2_049);

        Assert.Equal(Text(2_048, true), await pages.TextAsync(Request(2_048)));
        Assert.Equal(Text(2_049, false), await pages.TextAsync(Request(2_049)));
        Assert.Equal("head 2 False\n2048\n2049\nend False\n", await pages.TextAsync(Request(1_024, start: 2_047)));
        Assert.Equal(Text(0, false), await pages.TextAsync(Request(1_024, start: 2_049)));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(5, true)]
    public async Task A_page_for_no_rows_tells_whether_there_are_some(int table, bool more)
    {
        using var pages = new Pages();
        pages.Source["a"] = Points(table);
        var writer = new PageWriter();

        Assert.Equal(Text(0, more), await pages.TextAsync(Request(0), writer));

        Assert.Equal(["end", "head"], writer.Calls);
        Assert.Equal(1, Assert.Single(pages.Source.Queries).Page!.Count);
    }

    [Fact]
    public async Task The_extra_row_is_not_decoded_if_it_stands_alone()
    {
        using var pages = new Pages();
        pages.Source["a"] = Points(5);
        pages.Source.ChunkRows = 2;
        var decoded = 0;
        pages.Source.BeforeDecode = () => decoded++;

        Assert.Equal(Text(4, true), await pages.TextAsync(Request(4)));

        Assert.Equal(2, decoded);
    }

    /// <summary>A column of the key that is also written stands in both parts.</summary>
    [Fact]
    public async Task The_source_is_asked_once_with_the_key_before_the_columns_and_for_one_row_more()
    {
        using var pages = new Pages();
        pages.Source["a"] = [];
        var layer = Layer("block", "parcel");
        var request = new FeatureRequest(
            layer,
            new Box(1, 2, 3, 4),
            new IsNull("owner"),
            7,
            3_000_000_000,
            ["parcel", "İlçe"],
            FakeProjection.Degrees
        );

        await pages.TextAsync(request);

        var query = Assert.Single(pages.Source.Queries);
        Assert.Equal(["block", "parcel", "parcel", "İlçe"], query.Columns);
        Assert.Equal(new PageRange(8, 3_000_000_000, null), query.Page);
        Assert.Equal((QueryPurpose.Features, request.Box), (query.Purpose, query.Box));
        Assert.Same(request.Filter, query.Filter);
        Assert.Same(layer, query.Layer);
        Assert.Equal(0, query.Tolerance); // every digit
        Assert.Equal(1, pages.Source.Calls);
    }

    [Fact]
    public async Task Numbers_in_the_system_of_the_table_stay_as_they_are()
    {
        double[] xy = [-0.0, 0.1 + 0.2, 1e-300, double.Epsilon, 4_321.123456789012, -20_037_508.342789244];
        using var pages = new Pages();
        pages.Source["a"] = [new Row(1, 0, GeometryKind.Line, xy) { Values = ["1"] }];
        pages.World.Projection.OnTransform = _ => Assert.Fail("There is nothing to transform.");
        var writer = new PageWriter();

        // The id decides: another object with the same id is the same system.
        await pages.TextAsync(Request(1, crs: FakeProjection.Metres with { MetresPerUnit = 2 }), writer);

        Assert.Equal(
            xy.Select(BitConverter.DoubleToInt64Bits),
            Assert.Single(writer.Shapes).Xy.Select(BitConverter.DoubleToInt64Bits)
        );
    }

    /// <summary>East first, whatever the system says: turning the numbers is the work of the writer.</summary>
    [Fact]
    public async Task Other_systems_are_transformed_on_a_copy()
    {
        using var pages = new Pages();
        pages.Source["a"] =
        [
            Point(100_000),
            new Row(2, 0, GeometryKind.Empty, 2e5, 1e5, 3e5, 4e5, 5e5, 6e5)
            {
                Values = ["2"],
                Shapes =
                [
                    new(
                        GeometryKind.Point,
                        [
                            [1],
                        ]
                    ),
                    new(
                        GeometryKind.Line,
                        [
                            [2],
                        ]
                    ),
                ],
            },
            new Row(3, 0, GeometryKind.Empty) { Values = ["3"] },
        ];
        var writer = new PageWriter();

        var request = Request(3, crs: FakeProjection.Degrees with { NorthFirst = true });
        Assert.Equal("head 3 False\n100000\n2\n3\nend False\n", await pages.TextAsync(request, writer));

        Assert.Equal(["100000", "2", "2", "3"], writer.Shapes.Select(shape => shape.Key));
        Assert.Equal(
            [GeometryKind.Point, GeometryKind.Point, GeometryKind.Line, GeometryKind.Empty],
            writer.Shapes.Select(shape => shape.Kind)
        );
        Assert.Equal([1, -1, 2, 1, 3, 4, 5, 6], writer.Shapes.SelectMany(shape => shape.Xy));
        Assert.Equal([1e5, -1e5, 2e5, 1e5, 3e5, 4e5, 5e5, 6e5], writer.Stored);
    }
}

/// <summary>Alone, because it counts what the whole process allocates.</summary>
[Collection(nameof(Alone))]
public sealed class FeaturePageAllocationTests
{
    private const int Rows = 10_000;

    [CollectionDefinition(nameof(Alone), DisableParallelization = true)]
    public sealed class Alone;

    /// <summary>The least of some runs, without what the fake source and the writer need themselves.</summary>
    [Fact]
    public async Task Ten_thousand_rows_cost_no_object_each()
    {
        using var pages = new Pages();
        pages.Source["a"] = Points(Rows);
        var request = Request(Rows, crs: FakeProjection.Degrees);
        var (fakes, all) = (long.MaxValue, long.MaxValue);
        for (var run = 0; run < 10; run++)
        {
            var start = GC.GetTotalAllocatedBytes(precise: true);
            await ReadWithoutEngineAsync(pages);
            fakes = Math.Min(fakes, GC.GetTotalAllocatedBytes(precise: true) - start);

            start = GC.GetTotalAllocatedBytes(precise: true);
            using (var page = await pages.ReadAsync(request, new Copier()))
            {
                Assert.Equal((Rows, Rows * 16L), (page.Returned, page.Length));
            }
            all = Math.Min(all, GC.GetTotalAllocatedBytes(precise: true) - start);
        }

        Assert.InRange(all - fakes, 0, 100_000);
    }

    private static async Task ReadWithoutEngineAsync(Pages pages)
    {
        var query = new LayerQuery(Layer("id"), QueryPurpose.Features, null, null, null, 0, 0, new(Rows + 1, 0, null));
        using var lease = pages.World.Budget.TryOpen(MemoryShare.Features, 4 << 20)!;
        using var target = new NativeWriter(lease);
        await foreach (var chunk in pages.Source.ReadAsync([query], lease, TestContext.Current.CancellationToken))
        {
            using (chunk)
            using (var shapes = pages.Source.Decode(chunk, lease).Batch)
            {
                new Copier().WriteBatch(chunk, chunk.Count, shapes, shapes.Xy, target);
            }
        }
    }

    private sealed class Copier : IFeatureWriter
    {
        public string ContentType => "test/copy";

        public void WriteBatch(
            RawChunk rows,
            int count,
            GeometryBatch shapes,
            ReadOnlySpan<double> xy,
            IBufferWriter<byte> body
        )
        {
            for (var row = 0; row < count; row++) // one point each
            {
                MemoryMarshal.AsBytes(xy.Slice(2 * row, 2)).CopyTo(body.GetSpan(16));
                body.Advance(16);
            }
        }

        public void WriteHead(int returned, bool more, IBufferWriter<byte> start) { }

        public void WriteEnd(bool more, IBufferWriter<byte> end) { }
    }
}
