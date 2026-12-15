using System.Runtime.CompilerServices;
using Mapvolt.Core;
using static Mapvolt.Engine.Tests.Pages;

namespace Mapvolt.Engine.Tests;

/// <summary>Sources that end in another way than they promised.</summary>
public sealed class BrokenSourceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The fake source, with an end of its own and another answer of the decoder.</summary>
    private sealed class Broken(FakeSource inner, Func<DecodeResult, DecodeResult>? decoded = null)
        : IVectorSources,
            IVectorSource
    {
        /// <summary>After the last chunk comes one more: of a page without rows, of a count with a number.</summary>
        public bool ComesAgain { get; init; }

        public Exception? FailsAtTheEnd { get; init; }

        public IVectorSource Get(string name) => this;

        public async IAsyncEnumerable<RawChunk> ReadAsync(
            IReadOnlyList<LayerQuery> queries,
            IMemoryLease memory,
            [EnumeratorCancellation] CancellationToken ct
        )
        {
            var chunks = 0;
            await foreach (var chunk in inner.ReadAsync(queries, memory, ct))
            {
                chunks++;
                yield return chunk;
            }
            if (ComesAgain)
            {
                var isCount = queries[0].Purpose == QueryPurpose.Count;
                inner.Forge = chunk => (chunk.Layer, isCount ? 0 : chunks);
                inner["a"] = isCount ? Points(1) : [];
                await foreach (var chunk in inner.ReadAsync(queries, memory, ct))
                {
                    yield return chunk;
                }
            }
            if (FailsAtTheEnd is { } error)
            {
                throw error;
            }
        }

        public DecodeResult Decode(RawChunk chunk, IMemoryLease memory) =>
            (decoded ?? (result => result))(inner.Decode(chunk, memory));

        public ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct) =>
            throw new NotSupportedException();

        public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static FeatureReader Reader(Pages pages, Broken source) =>
        new(source, pages.World.Projection, pages.World.Budget, pages.World.Slots);

    /// <summary>A chunk after the last one shows that the source has lost its place, also without rows.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public async Task A_chunk_after_the_last_one_ends_the_page(int rows)
    {
        using var pages = new Pages();
        pages.Source["a"] = Points(rows);
        var reader = Reader(pages, new Broken(pages.Source) { ComesAgain = true });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reader.ReadAsync(Request(4), new PageWriter(), pages.Limits, Ct).AsTask()
        );
        pages.World.AssertIdle();
    }

    /// <summary>It may be the first word about rows that never came.</summary>
    [Fact]
    public async Task An_error_after_the_last_chunk_ends_page_and_count()
    {
        using var pages = new Pages();
        pages.Source["a"] = Points(1);
        var expected = new MapvoltException(ErrorKind.SourceUnavailable, "The database does not answer.");
        var reader = Reader(pages, new Broken(pages.Source) { FailsAtTheEnd = expected });

        var page = () => reader.ReadAsync(Request(4), new PageWriter(), pages.Limits, Ct).AsTask();
        var count = () => reader.CountAsync(Layer("id"), null, null, pages.Limits, Ct).AsTask();

        Assert.Same(expected, await Assert.ThrowsAsync<MapvoltException>(page));
        Assert.Same(expected, await Assert.ThrowsAsync<MapvoltException>(count));
        pages.World.AssertIdle();
    }

    /// <summary>Row 2 of 3 has no shape. Whatever the decoder says about it, the page is not written without it.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task A_row_that_lost_its_shape_is_never_passed_over(int skipped)
    {
        using var pages = new Pages();
        pages.Source["a"] = [Point(1), Point(2) with { IsSurface = true }, Point(3)];
        var source = new Broken(pages.Source, result => new DecodeResult(result.Batch, skipped));
        var writer = new PageWriter();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Reader(pages, source).ReadAsync(Request(3), writer, pages.Limits, Ct).AsTask()
        );

        Assert.Empty(writer.Calls);
        pages.World.AssertIdle();
    }

    /// <summary>Two answers, or one that is not the last, are no number.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_count_takes_one_answer_and_no_more(bool comesTwice)
    {
        using var pages = new Pages();
        pages.Source["a"] = Points(1);
        pages.Source.EndsEmpty = !comesTwice; // the number comes in a chunk that is not the last
        pages.Source.ChunkRows = 1;
        var source = new Broken(pages.Source) { ComesAgain = comesTwice };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Reader(pages, source).CountAsync(Layer("id"), null, null, pages.Limits, Ct).AsTask()
        );
        pages.World.AssertIdle();
    }
}
