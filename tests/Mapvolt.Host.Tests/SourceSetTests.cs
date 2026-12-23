using Mapvolt.Config;
using Mapvolt.Core;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The pools of a document, one for each source. Whether a connection without a value is an error of the start or a source
/// that is down depends on where the document came from.
/// </summary>
[Trait("Package", "Start")]
public sealed class SourceSetTests
{
    private const string Text = "Source b: the connection env:B has no value.";

    private static readonly ConfigurationDocument _document = ConfigurationDocument
        .Parse(
            """
            version: 1
            sources:
              c: { type: postgis, connection: "env:C" }
              b: { type: postgis, connection: "env:B" }
              a: { type: postgis, connection: "env:A" }
            layers:
              one: { source: b, table: t.one }
            """
        )
        .Document!;

    private readonly List<Pool> _pools = [];

    private sealed class Pool(string name) : IVectorSources, IAsyncDisposable
    {
        public string Name { get; } = name;
        public int Disposed { get; private set; }
        public IVectorSource Source { get; } = new LoopRig(LoopRig.Fits);

        public IVectorSource Get(string name)
        {
            Assert.Equal(Name, name);
            return Source;
        }

        public ValueTask DisposeAsync()
        {
            Disposed++;
            return ValueTask.CompletedTask;
        }
    }

    /// <param name="fails">What the pool of a source fails with; null: it opens.</param>
    private IVectorSources Create(bool stored, Func<string, Exception?> fails) =>
        StartMembers.CreateSources(_document, stored, stored ? "revision 2" : "m.yaml", source =>
        {
            if (fails(source.Name) is { } error)
            {
                throw error;
            }
            _pools.Add(new Pool(source.Name));
            return _pools[^1];
        });

    private static MapvoltException Wrong(string text) => new(ErrorKind.InvalidParameter, text);

    [Fact]
    public async Task Every_source_has_its_own_pool_and_each_is_closed_once()
    {
        var sources = Create(stored: true, _ => null);

        Assert.Equal(["c", "b", "a"], _pools.Select(p => p.Name));
        Assert.All(_pools, p => Assert.Same(p.Source, sources.Get(p.Name)));
        Assert.All(_pools, p => Assert.Equal(0, p.Disposed));
        await Assert.IsType<IAsyncDisposable>(sources, exactMatch: false).DisposeAsync();
        Assert.All(_pools, p => Assert.Equal(1, p.Disposed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_error_that_nobody_expects_closes_the_pools_before_it_and_comes_through(bool stored)
    {
        var error = new InvalidOperationException("boom");

        Assert.Same(error, Record.Exception(() => Create(stored, name => name == "a" ? error : null)));
        Assert.Equal([("c", 1), ("b", 1)], _pools.Select(p => (p.Name, p.Disposed)));
    }

    [Fact]
    public void A_document_of_the_command_line_is_refused_with_a_line_for_each_source()
    {
        var error = Assert.Throws<StartupRefusedException>(() =>
            Create(stored: false, name => name == "b" ? null : Wrong($"Source {name} is wrong."))
        );

        Assert.Equal(["m.yaml: Source c is wrong.", "m.yaml: Source a is wrong."], error.Lines);
        Assert.Equal(1, Assert.Single(_pools).Disposed);
    }

    /// <summary>It answers as a database that is away does, and says what helps. It is not the table that is at fault.</summary>
    [Fact]
    public async Task A_source_of_a_stored_revision_without_a_connection_is_down()
    {
        var ct = TestContext.Current.CancellationToken;
        var sources = Create(stored: true, name => name == "b" ? Wrong(Text) : null);
        var source = sources.Get("b");
        var chunks = source.ReadAsync([], null!, ct); // it fails at the first chunk, not here

        await IsDownAsync(async () => await source.InspectAsync(_document.Layers[0], ct));
        await IsDownAsync(async () => await chunks.GetAsyncEnumerator(ct).MoveNextAsync());
        await IsDownAsync(async () => await source.PollAsync(AccessHost.Layer("one", []), ct));
        Assert.Same(_pools[0].Source, sources.Get("c"));
        await Assert.IsType<IAsyncDisposable>(sources, exactMatch: false).DisposeAsync();
        Assert.All(_pools, p => Assert.Equal(1, p.Disposed));

        static async Task IsDownAsync(Func<Task> ask)
        {
            var error = await Assert.ThrowsAsync<MapvoltException>(ask);
            Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
            Assert.Equal(
                Text
                    + " After the change, restart the server, unless it is the file of a new source: plan and apply read that one again.",
                error.Message
            );
            Assert.Null(error.InnerException);
            Assert.Null(error.StaleLayer);
        }
    }
}
