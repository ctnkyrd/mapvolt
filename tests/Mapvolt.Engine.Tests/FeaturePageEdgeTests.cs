using System.Runtime.CompilerServices;
using Mapvolt.Core;
using static Mapvolt.Engine.Tests.Pages;

namespace Mapvolt.Engine.Tests;

/// <summary>Callers and sources that do what they should not.</summary>
public sealed class FeaturePageEdgeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The fake source, with something more at its end.</summary>
    private sealed class Ending(FakeSource inner, Func<CancellationToken, Exception?> atTheEnd, Exception? whenClosed)
        : IVectorSources,
            IVectorSource
    {
        public IVectorSource Get(string name) => this;

        public async IAsyncEnumerable<RawChunk> ReadAsync(
            IReadOnlyList<LayerQuery> queries,
            IMemoryLease memory,
            [EnumeratorCancellation] CancellationToken ct
        )
        {
            try
            {
                await foreach (var chunk in inner.ReadAsync(queries, memory, ct))
                {
                    yield return chunk;
                }
                if (atTheEnd(ct) is { } error)
                {
                    throw error;
                }
            }
            finally
            {
                if (whenClosed is not null)
                {
                    throw whenClosed;
                }
            }
        }

        public DecodeResult Decode(RawChunk chunk, IMemoryLease memory) => inner.Decode(chunk, memory);

        public ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct) =>
            throw new NotSupportedException();

        public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static Task<FeaturePage> ReadAsync(Pages pages, Ending source, IFeatureWriter? writer = null) =>
        new FeatureReader(source, pages.World.Projection, pages.World.Budget, pages.World.Slots)
            .ReadAsync(Request(4), writer ?? new PageWriter(), pages.Limits, Ct)
            .AsTask();

    [Fact]
    public async Task A_page_disposed_while_it_is_sent_returns_its_memory_when_sending_ends()
    {
        using var pages = new Pages();
        pages.Source["a"] = Points(1);
        var page = await pages.ReadAsync(
            Request(1),
            new PageWriter { OnBatch = body => PageWriter.Fill(body, 300_000) }
        );
        var client = new Client { OnFlush = page.Dispose };

        await page.CopyToAsync(client, Ct);

        Assert.Equal(page.Length, client.Bytes.Length);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => page.CopyToAsync(new Client(), Ct).AsTask());
        pages.World.AssertIdle();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public async Task A_count_that_no_page_can_have_is_a_mistake_of_the_caller(int count)
    {
        using var pages = new Pages();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => pages.ReadAsync(Request(count)));
        pages.World.AssertIdle();
    }

    [Fact]
    public async Task A_cancellation_that_nobody_asked_for_is_an_error_of_the_source()
    {
        using var pages = new Pages();
        pages.Source["a"] = Points(1);
        var own = new TaskCanceledException("a timeout of its own");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ReadAsync(pages, new Ending(pages.Source, _ => own, null))
        );

        Assert.Same(own, error.InnerException);
        pages.World.AssertIdle();
    }

    [Fact]
    public async Task An_error_while_the_query_closes_does_not_hide_the_first_one()
    {
        using var pages = new Pages();
        pages.Source["a"] = Points(1);
        var first = new FormatException("the first error");
        var source = new Ending(pages.Source, _ => null, new IOException("the connection is broken"));

        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            ReadAsync(pages, source, new PageWriter { OnBatch = _ => throw first })
        );

        Assert.Same(first, error);
        pages.World.AssertIdle();
    }

    /// <summary>As for maps: a source that fails because the deadline closed its connection.</summary>
    [Fact]
    public async Task An_error_caused_by_the_deadline_has_its_text()
    {
        using var pages = new Pages();
        pages.Source["a"] = Points(1);
        pages.Limits = Scene.Limits(0.05);
        var source = new Ending(
            pages.Source,
            ct =>
            {
                ct.WaitHandle.WaitOne();
                return new IOException("the socket is closed");
            },
            null
        );

        var error = await Assert.ThrowsAsync<MapvoltException>(() => ReadAsync(pages, source));

        Assert.StartsWith("The page was not finished within 0.05 seconds.", error.Message, StringComparison.Ordinal);
        Assert.IsType<IOException>(error.InnerException);
        pages.World.AssertIdle();
    }
}
