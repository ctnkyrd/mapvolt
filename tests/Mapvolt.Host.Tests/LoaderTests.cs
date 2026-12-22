using System.Collections.Immutable;
using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Projection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mapvolt.Host.Tests;

/// <summary>The compile against the database that runs after the port is open, with sources that answer as a test says.</summary>
public sealed class LoaderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(10);

    private const string Document = """
        version: 1
        sources:
          city: { type: postgis, connection: "env:CITY_DB_NOT_USED" }
        layers:
          roads: { source: city, table: osm.roads, properties: [cls] }
        """;

    private sealed class Lifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _started = new();
        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public bool Stopped { get; private set; }

        public void StopApplication() => Stopped = true;

        public void Open() => _started.Cancel();
    }

    private sealed class Sources(Func<int, Task<LayerFacts>> inspect) : IVectorSources, IVectorSource
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public IVectorSource Get(string name) => this;

        public ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct) =>
            new(inspect(Interlocked.Increment(ref _calls)).WaitAsync(ct));

        public IAsyncEnumerable<RawChunk> ReadAsync(
            IReadOnlyList<LayerQuery> queries,
            IMemoryLease memory,
            CancellationToken ct
        ) => throw new NotSupportedException();

        public DecodeResult Decode(RawChunk chunk, IMemoryLease memory) => throw new NotSupportedException();

        public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) =>
            new((DataFingerprint?)null);
    }

    private static LayerFacts Facts() =>
        new(
            new Crs("EPSG:3857", false, false, 1, new Box(-20037508, -20037508, 20037508, 20037508)),
            null,
            [],
            false,
            1000,
            null,
            null,
            [new AttributeColumn("cls", AttributeType.Int32)],
            []
        );

    private static MapvoltException Down() =>
        new(ErrorKind.SourceUnavailable, "Source city does not answer. Try again in a moment.");

    private sealed class Rig
    {
        public Rig(Sources sources, string text = Document)
        {
            Sources = sources;
            Loader = new SnapshotLoader(
                ConfigurationDocument.Parse(text).Document!,
                "mapvolt.yaml",
                sources,
                new ClosedFormProjection(),
                State,
                Outcome,
                Secrets.None,
                Lifetime,
                NullLogger<SnapshotLoader>.Instance,
                Errors,
                Quick
            );
        }

        public Sources Sources { get; }
        public ServerState State { get; } = new();
        public Outcome Outcome { get; } = new();
        public Lifetime Lifetime { get; } = new();
        public StringWriter Errors { get; } = new();
        public SnapshotLoader Loader { get; }

        public async Task StartAsync()
        {
            await Loader.StartAsync(Ct);
            Lifetime.Open();
        }

        public async Task UntilAsync(Func<bool> done)
        {
            var limit = DateTime.UtcNow.AddSeconds(10);
            while (!done() && DateTime.UtcNow < limit)
            {
                await Task.Delay(5, Ct);
            }
            Assert.True(done(), "The condition was not met in 10 seconds.");
        }
    }

    [Fact]
    public async Task Nothing_is_loaded_before_the_port_is_open()
    {
        var rig = new Rig(new Sources(_ => Task.FromResult(Facts())));

        await rig.Loader.StartAsync(Ct);
        await Task.Delay(50, Ct);

        Assert.Equal(0, rig.Sources.Calls);
        Assert.False(rig.State.IsReady);
        Assert.Equal("starting", rig.State.Status);
    }

    [Fact]
    public async Task A_source_that_answers_gives_an_active_snapshot_with_revision_0()
    {
        var rig = new Rig(new Sources(_ => Task.FromResult(Facts())));

        await rig.StartAsync();
        await rig.UntilAsync(() => rig.State.IsReady);

        Assert.Equal(0, rig.State.Current!.Revision); // no stored revision
        Assert.Equal(["roads"], rig.State.Current.Layers.Keys);
        Assert.Equal("ready", rig.State.Status);
        Assert.Equal(0, rig.Outcome.ExitCode);
        Assert.False(rig.Lifetime.Stopped);
    }

    [Fact]
    public async Task A_busy_source_is_tried_again_like_one_that_does_not_answer()
    {
        // A statement timeout or a full connection pool says nothing about the document.
        var rig = new Rig(
            new Sources(call =>
                call < 3
                    ? Task.FromException<LayerFacts>(
                        new MapvoltException(ErrorKind.Busy, "The database is busy. Try again in a moment.")
                    )
                    : Task.FromResult(Facts())
            )
        );

        await rig.StartAsync();
        // Ready comes after the first round; the layer is drawn after the first round that gets an answer.
        await rig.UntilAsync(() => rig.State.Current?.Layers.Count == 1);

        Assert.Equal(3, rig.Sources.Calls);
        Assert.Equal(0, rig.Outcome.ExitCode);
        Assert.False(rig.Lifetime.Stopped);
    }

    [Fact]
    public async Task A_source_that_does_not_answer_is_tried_again_and_the_server_is_ready_and_degraded_meanwhile()
    {
        var answers = false;
        var rig = new Rig(
            new Sources(_ =>
                Volatile.Read(ref answers) ? Task.FromResult(Facts()) : Task.FromException<LayerFacts>(Down())
            )
        );

        await rig.StartAsync();
        await rig.UntilAsync(() => rig.Sources.Calls >= 3);
        Assert.True(rig.State.IsReady);
        Assert.Equal("degraded", rig.State.Status);
        Assert.Empty(rig.State.Current!.Layers);
        Volatile.Write(ref answers, true);
        await rig.UntilAsync(() => rig.State.Current.Layers.Count == 1);

        Assert.Equal("ready", rig.State.Status);
        Assert.Equal(0, rig.Outcome.ExitCode);
    }

    [Fact]
    public async Task An_unexpected_failure_keeps_the_server_alive_and_not_ready_and_is_tried_again()
    {
        var rig = new Rig(
            new Sources(call =>
                call == 1
                    ? Task.FromException<LayerFacts>(new InvalidOperationException("boom"))
                    : Task.FromResult(Facts())
            )
        );

        await rig.StartAsync();
        await rig.UntilAsync(() => rig.State.IsReady);

        Assert.Equal(2, rig.Sources.Calls);
        Assert.False(rig.Lifetime.Stopped);
    }

    [Fact]
    public async Task An_error_that_the_database_shows_in_the_document_ends_the_process_with_the_list()
    {
        var rig = new Rig(
            new Sources(_ =>
                Task.FromException<LayerFacts>(
                    new MapvoltException(ErrorKind.InvalidParameter, "Table osm.roads has no column cls.")
                )
            )
        );

        await rig.StartAsync();
        await rig.UntilAsync(() => rig.Lifetime.Stopped);

        Assert.Equal(1, rig.Outcome.ExitCode);
        Assert.False(rig.State.IsReady);
        var lines = rig.Errors.ToString().TrimEnd().Split('\n');
        Assert.NotEmpty(lines);
        Assert.All(lines, line => Assert.Matches(@"^mapvolt\.yaml:\d+:\d+: \S", line));
        Assert.Contains(lines, line => line.Contains("osm.roads", StringComparison.Ordinal));
        Assert.Equal(1, rig.Sources.Calls);
    }

    [Fact]
    public async Task The_errors_on_the_error_stream_go_through_the_secrets_filter()
    {
        var sources = new Sources(_ =>
            Task.FromException<LayerFacts>(
                new MapvoltException(ErrorKind.InvalidParameter, "Table osm.roads: password hunter2 refused.")
            )
        );
        var rig = new Rig(sources);
        var filtered = new SnapshotLoader(
            ConfigurationDocument.Parse(Document).Document!,
            "mapvolt.yaml",
            sources,
            new ClosedFormProjection(),
            rig.State,
            rig.Outcome,
            new Secrets(["Host=h;Password=hunter2"]),
            rig.Lifetime,
            NullLogger<SnapshotLoader>.Instance,
            rig.Errors,
            Quick
        );

        await filtered.StartAsync(Ct);
        rig.Lifetime.Open();
        await rig.UntilAsync(() => rig.Lifetime.Stopped);

        Assert.DoesNotContain("hunter2", rig.Errors.ToString(), StringComparison.Ordinal);
        Assert.Contains("***", rig.Errors.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_texts_of_the_log_use_the_singular_for_one_error_and_one_layer()
    {
        var log = new Messages();
        var refused = new Sources(_ =>
            Task.FromException<LayerFacts>(new MapvoltException(ErrorKind.InvalidParameter, "Table t is wrong."))
        );
        var rig = new Rig(refused);
        var loader = new SnapshotLoader(
            ConfigurationDocument.Parse(Document).Document!,
            "mapvolt.yaml",
            refused,
            new ClosedFormProjection(),
            rig.State,
            rig.Outcome,
            Secrets.None,
            rig.Lifetime,
            log,
            rig.Errors,
            Quick
        );
        await loader.StartAsync(Ct);
        rig.Lifetime.Open();
        await rig.UntilAsync(() => rig.Lifetime.Stopped);

        var good = new Rig(new Sources(_ => Task.FromResult(Facts())));
        var goodLoader = new SnapshotLoader(
            ConfigurationDocument.Parse(Document).Document!,
            "mapvolt.yaml",
            good.Sources,
            new ClosedFormProjection(),
            good.State,
            good.Outcome,
            Secrets.None,
            good.Lifetime,
            log,
            good.Errors,
            Quick
        );
        await goodLoader.StartAsync(Ct);
        good.Lifetime.Open();
        await good.UntilAsync(() => good.State.IsReady);
        // The state is ready a moment before the line is written.
        await good.UntilAsync(() => log.Snapshot().Any(l => l.Contains("loaded:", StringComparison.Ordinal)));

        var lines = log.Snapshot();
        Assert.Contains(lines, l => l.Contains("1 error, listed", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("loaded: 1 layer, revision", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("1 errors") || l.Contains("1 layers"));
    }

    private sealed class Messages : ILogger<SnapshotLoader>
    {
        private readonly List<string> _lines = [];

        public string[] Snapshot()
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            lock (_lines)
            {
                _lines.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task Stopping_ends_a_wait_for_a_database_at_once()
    {
        var rig = new Rig(new Sources(_ => Task.FromException<LayerFacts>(Down())));
        await rig.StartAsync();
        await rig.UntilAsync(() => rig.Sources.Calls >= 1);

        await rig.Loader.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        var calls = rig.Sources.Calls;
        await Task.Delay(100, Ct);
        Assert.Equal(calls, rig.Sources.Calls);
    }

    [Fact]
    public async Task Stopping_ends_a_query_that_never_answers()
    {
        var rig = new Rig(new Sources(_ => new TaskCompletionSource<LayerFacts>().Task));
        await rig.StartAsync();
        await rig.UntilAsync(() => rig.Sources.Calls >= 1);

        await rig.Loader.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.False(rig.State.IsReady);
        Assert.Equal(0, rig.Outcome.ExitCode);
    }

    [Fact]
    public async Task A_document_without_layers_is_ready_without_asking_any_database()
    {
        var rig = new Rig(new Sources(_ => throw new InvalidOperationException("no call expected")), "version: 1\n");

        await rig.StartAsync();
        await rig.UntilAsync(() => rig.State.IsReady);

        Assert.Equal(0, rig.Sources.Calls);
        Assert.Empty(rig.State.Current!.Layers);
    }

    [Fact]
    public void Swapping_the_snapshot_is_seen_by_the_next_reader_as_a_whole()
    {
        var state = new ServerState();
        var first = new Snapshot(
            1,
            "a",
            ServerOf("one"),
            [],
            [],
            System.Collections.Frozen.FrozenDictionary<string, CompiledLayer>.Empty
        );
        var second = first with { Revision = 2, Digest = "b" };

        state.Activate(first);
        Assert.Same(first, state.Current);
        state.Activate(second);

        Assert.Same(second, state.Current);
    }

    private static ServerSettings ServerOf(string title) =>
        ConfigurationDocument.Parse($"version: 1\nserver: {{ title: {title} }}\n").Document!.Server;
}
