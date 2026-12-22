using System.Collections.Concurrent;
using System.Text;
using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Mapvolt.Projection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mapvolt.Host.Tests;

/// <summary>The loop of <see cref="SnapshotLoader"/> with tables that answer as a test says, on a clock that it moves.</summary>
internal sealed class LoopRig : IVectorSources, IVectorSource
{
    public const string Document = """
        version: 1
        sources:
          city: { type: postgis, connection: "env:LOOP_NOT_USED" }
          land: { type: postgis, connection: "env:LOOP_NOT_USED" }
        layers:
          lakes: { source: city, table: t.lakes, properties: [cls] }
          parks: { source: land, table: t.parks, properties: [cls] }
          roads: { source: city, table: t.roads, properties: [cls] }
        """;

    private static readonly ClosedFormProjection _projection = new();
    private readonly ApplicationLifetime _life = new(NullLogger<ApplicationLifetime>.Instance);
    private readonly ConcurrentQueue<(string Layer, double At)> _asked = new();
    private readonly LineLog _log = new();

    public LoopRig(
        Func<LayerDefinition, Task<LayerFacts>> answer,
        string text = Document,
        StringWriter? errors = null,
        ScriptedFiles? keys = null,
        long revision = 0
    )
    {
        Keys = keys is null ? null : new KeyFile("/etc/mapvolt/keys", keys, Clock, NullLogger.Instance);
        Errors = errors ?? new();
        Answer = answer;
        var document = ConfigurationDocument.Parse(text).Document!;
        var (pace, none) = (SnapshotLoader.RetryEvery, Secrets.None);
        var log = new LoggerFactory([new LineLoggerProvider(none, _log)]).CreateLogger<SnapshotLoader>();
        Loader =
            revision == 0
                ? new(
                    document,
                    "m.yaml",
                    this,
                    _projection,
                    State,
                    Outcome,
                    none,
                    _life,
                    log,
                    Errors,
                    pace,
                    Clock,
                    Keys
                )
                : StartMembers.StoredLoader(
                    revision,
                    document,
                    $"revision {revision}",
                    this,
                    _projection,
                    State,
                    Outcome,
                    none,
                    _life,
                    log,
                    Errors,
                    pace,
                    Clock,
                    Keys
                );
    }

    /// <summary>A document with the layers l1, l2 and so on, all of city.</summary>
    public static string Many(int layers) =>
        Document.Split("  lakes:")[0]
        + string.Concat(Enumerable.Range(1, layers).Select(i => $"  l{i}: {{ source: city, table: t.l{i} }}\n"));

    public Func<LayerDefinition, Task<LayerFacts>> Answer { get; set; }
    public ManualClock Clock { get; } = new();

    /// <summary>The file of keys with scripted reads, which the test checks itself; null without one.</summary>
    public KeyFile? Keys { get; }
    public ServerState State { get; } = new();
    public Outcome Outcome { get; } = new();
    public StringWriter Errors { get; }
    public SnapshotLoader Loader { get; }
    public bool Stopped => _life.ApplicationStopping.IsCancellationRequested;

    /// <summary>
    /// The lines of the log, without the line of the public layers that every load writes. The tests of the loop count
    /// the lines of rounds; <see cref="LoadLinesTests"/> test the lines of a load.
    /// </summary>
    public string[] Lines => [.. AllLines.Where(l => !l.Contains(": Public layers: ", StringComparison.Ordinal))];

    public string[] AllLines => [.. _log.Lines];
    public int Asked => _asked.Count;
    public string[] Drawn => [.. State.Current!.InOrder.Select(l => l.Definition.Name)];
    public string[] Off => [.. State.Current!.Unavailable.Select(l => l.Definition.Name)];

    public double[] AskedAt(string layer) => [.. _asked.Where(a => a.Layer == layer).Select(a => a.At)];

    public static Task<LayerFacts> Fits(LayerDefinition _) => Facts("cls");

    public static Task<LayerFacts> MissesColumn(LayerDefinition _) => Facts("other");

    public static Task<LayerFacts> Dropped(LayerDefinition layer) =>
        Fails(ErrorKind.InvalidParameter, $"Table {layer.Table} does not exist.");

    public static Task<LayerFacts> Silent(LayerDefinition _) => Fails(ErrorKind.SourceUnavailable);

    /// <summary>The source never answers, and it ignores its token too.</summary>
    public static Task<LayerFacts> Hangs(LayerDefinition _) => new TaskCompletionSource<LayerFacts>().Task;

    public static Task<LayerFacts> Fails(ErrorKind kind, string text = "The database is away.") =>
        Task.FromException<LayerFacts>(new MapvoltException(kind, text));

    private static Task<LayerFacts> Facts(string column)
    {
        var crs = _projection.Resolve("EPSG:3857");
        var box = new Box(3600000, 4800000, 3600256, 4800256); // the west edge is at 32.339 degrees
        var columns = new AttributeColumn(column, AttributeType.Int32);
        return Task.FromResult(new LayerFacts(crs, null, [], false, 1000, box, null, [columns], []));
    }

    public async Task StartAsync()
    {
        await Loader.StartAsync(TestContext.Current.CancellationToken);
        _life.NotifyStarted();
    }

    public Task StopWithinASecondAsync() => Loader.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(1));

    // Until the loop sleeps on the clock. Inside a round the only timer is the limit of 30 s of that round, and no sleep
    // of the contract has this length. So the clock never moves while a round runs, and every time is exact.
    public Task RestAsync() =>
        UntilAsync(() => Clock.Waits is { Length: > 0 } waits && !waits.Contains(TimeSpan.FromSeconds(30)), "rest");

    /// <summary>Moves the clock second by second. A round that becomes due is over before the next second.</summary>
    public async Task PassAsync(int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            Clock.Advance(TimeSpan.FromSeconds(1));
            await RestAsync();
        }
    }

    /// <summary>Waits in real time for work on other threads. Only a test that fails reaches the limit.</summary>
    public static async Task UntilAsync(Func<bool> done, string what)
    {
        var limit = DateTime.UtcNow.AddSeconds(10);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < limit, $"Not reached in 10 s: {what}.");
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }

    public IVectorSource Get(string name) => this;

    public ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct)
    {
        _asked.Enqueue((layer.Name, TimeSpan.FromTicks(Clock.GetTimestamp()).TotalSeconds));
        return new(Answer(layer));
    }

    public IAsyncEnumerable<RawChunk> ReadAsync(IReadOnlyList<LayerQuery> q, IMemoryLease m, CancellationToken ct) =>
        throw new NotSupportedException();

    public DecodeResult Decode(RawChunk chunk, IMemoryLease memory) => throw new NotSupportedException();

    public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) => default;

    /// <summary>A test reads the lines while the loop writes the next one, which a <see cref="StringWriter"/> does not allow.</summary>
    private sealed class LineLog : TextWriter
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value) => Lines.Enqueue(value ?? "");

        public override void Write(char value) => throw new NotSupportedException("The log is written in whole lines.");
    }
}
