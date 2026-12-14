using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Host.Tests;

/// <summary>Section 1.4: a source that is away makes the state degraded and never not ready.</summary>
public sealed class HealthTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Source(Func<IAsyncEnumerable<RawChunk>> read) : IVectorSource, IVectorSources
    {
        public IVectorSource Get(string name) => this;

        public ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct) =>
            throw new MapvoltException(ErrorKind.SourceUnavailable, "down");

        public IAsyncEnumerable<RawChunk> ReadAsync(
            IReadOnlyList<LayerQuery> queries,
            IMemoryLease memory,
            CancellationToken ct
        ) => read();

        public DecodeResult Decode(RawChunk chunk, IMemoryLease memory) => throw new NotSupportedException();

        public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) =>
            new((DataFingerprint?)null);
    }

    private static async IAsyncEnumerable<RawChunk> Fails(ErrorKind kind)
    {
        await Task.Yield();
        throw new MapvoltException(kind, "x");
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private static async IAsyncEnumerable<RawChunk> Empty()
    {
        await Task.Yield();
        yield break;
    }

    private static ServerState Ready()
    {
        var state = new ServerState();
        state.Activate(
            new Snapshot(1, "d", null!, [], [], System.Collections.Frozen.FrozenDictionary<string, CompiledLayer>.Empty)
        );
        return state;
    }

    private static async Task ReadAsync(IVectorSources sources, string name)
    {
        await foreach (var _ in sources.Get(name).ReadAsync([], null!, Ct)) { }
    }

    [Fact]
    public void The_state_is_starting_until_a_snapshot_is_active()
    {
        var state = new ServerState();

        Assert.Equal("starting", state.Status);
        Assert.False(state.IsReady);
    }

    [Fact]
    public async Task A_source_that_is_unavailable_is_named_and_the_error_is_still_thrown()
    {
        var state = Ready();
        var sources = new ObservedSources(new Source(() => Fails(ErrorKind.SourceUnavailable)), state);

        await Assert.ThrowsAsync<MapvoltException>(() => ReadAsync(sources, "city"));

        Assert.Equal("degraded", state.Status);
        Assert.Equal(["city"], state.DownSources);
        Assert.True(state.IsReady);
    }

    [Fact]
    public async Task An_answer_of_one_source_does_not_clear_the_failure_of_another()
    {
        var state = Ready();
        await Assert.ThrowsAsync<MapvoltException>(() =>
            ReadAsync(new ObservedSources(new Source(() => Fails(ErrorKind.SourceUnavailable)), state), "city")
        );

        await ReadAsync(new ObservedSources(new Source(Empty), state), "parks");

        Assert.Equal(["city"], state.DownSources);
    }

    [Fact]
    public async Task The_next_answer_of_the_same_source_clears_it()
    {
        var state = Ready();
        await Assert.ThrowsAsync<MapvoltException>(() =>
            ReadAsync(new ObservedSources(new Source(() => Fails(ErrorKind.SourceUnavailable)), state), "city")
        );

        await ReadAsync(new ObservedSources(new Source(Empty), state), "city");

        Assert.Equal("ready", state.Status);
        Assert.Empty(state.DownSources);
    }

    [Theory]
    [InlineData(ErrorKind.Busy)]
    [InlineData(ErrorKind.LimitReached)]
    [InlineData(ErrorKind.InvalidParameter)]
    public async Task Other_failures_do_not_make_a_source_down(ErrorKind kind)
    {
        var state = Ready();

        await Assert.ThrowsAsync<MapvoltException>(() =>
            ReadAsync(new ObservedSources(new Source(() => Fails(kind)), state), "city")
        );

        Assert.Equal("ready", state.Status);
    }

    [Fact]
    public async Task An_inspection_that_finds_the_source_down_is_seen_too()
    {
        var state = Ready();
        var sources = new ObservedSources(new Source(Empty), state);

        await Assert.ThrowsAsync<MapvoltException>(async () => await sources.Get("city").InspectAsync(null!, Ct));

        Assert.Equal(["city"], state.DownSources);
    }

    [Fact]
    public async Task The_ready_endpoint_names_the_sources_that_are_down_with_status_200()
    {
        await using var host = await RunningHost.StartAsync();
        var state = host.Services.GetService(typeof(ServerState)) as ServerState;

        state!.SourceFailed("city");
        state.SourceFailed("al\"pha");
        using var degraded = await host.Client.GetAsync("/health/ready", Ct);
        state.SourceWorked("city");
        state.SourceWorked("al\"pha");
        using var ready = await host.Client.GetAsync("/health/ready", Ct);

        Assert.Equal(System.Net.HttpStatusCode.OK, degraded.StatusCode);
        Assert.Equal(
            """{"status":"degraded","sources":["al\u0022pha","city"]}""",
            await degraded.Content.ReadAsStringAsync(Ct)
        );
        Assert.Equal("""{"status":"ready"}""", await ready.Content.ReadAsStringAsync(Ct));
    }
}
