using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Engine;
using Mapvolt.Projection;
using Mapvolt.Render;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mapvolt.Host.Tests;

/// <summary>
/// One configuration, wired as the host wires it, on a source that answers as a test says. It is the only place where the
/// tests of the switch build a <see cref="LiveConfiguration"/> on their own.
/// </summary>
internal sealed class FakeConfiguration : IVectorSources, IVectorSource, IAsyncDisposable
{
    private static readonly ClosedFormProjection _projection = new();
    private readonly List<string> _asked = [];
    private int _disposals;

    /// <summary>The document of <see cref="LoopRig"/> with a title that tells the revision.</summary>
    /// <param name="off">Layers whose table does not answer when the snapshot is compiled.</param>
    /// <param name="answer">What the other tables answer. Null: they fit.</param>
    /// <param name="ask">What the loop is told to ask. Null: what the compile could not check.</param>
    public static async Task<FakeConfiguration> CreateAsync(
        long revision,
        TimeProvider? clock = null,
        ILoggerFactory? log = null,
        int deadline = 10,
        string[]? off = null,
        Func<LayerDefinition, Task<LayerFacts>>? answer = null,
        string[]? ask = null
    )
    {
        var text = $"server: {{ title: Revision {revision} }}\nlimits: {{ deadline: {deadline}s }}\n{LoopRig.Document}";
        var parsed = ConfigurationDocument.Parse(text);
        Assert.True(parsed.IsValid, "The document is refused:\n" + string.Join("\n", parsed.Errors));
        var it = new FakeConfiguration();
        it.Inspect = (layer, _) =>
            off?.Contains(layer.Name) == true ? LoopRig.Silent(layer) : (answer ?? LoopRig.Fits)(layer);
        var state = new ServerState();
        var sources = new ObservedSources(it, state, time: clock);
        var ct = TestContext.Current.CancellationToken;
        var result = await SnapshotCompiler.CompileActiveAsync(parsed.Document!, revision, it, _projection, ct);
        state.Activate(result.Snapshot);
        it._asked.Clear();

        var life = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
        life.NotifyStarted(); // a server that switches has started
        var loop = new SnapshotLoader(
            parsed.Document!,
            "m.yaml",
            sources,
            _projection,
            state,
            new Outcome(),
            Secrets.None,
            life,
            (log ?? NullLoggerFactory.Instance).CreateLogger<SnapshotLoader>(),
            TextWriter.Null,
            SnapshotLoader.RetryEvery,
            clock
        );
        loop.Adopt(ask is null ? result.Unchecked : [.. ask], result.Warnings);
        it.Live = new LiveConfiguration(
            parsed.Document!,
            state,
            new MapRenderer(sources, _projection, new SkiaRasterizer(), new PngEncoder(), Budget, Slots),
            new FeatureReader(sources, _projection, Budget, Slots),
            loop,
            it
        );
        it.Sources = sources;
        return it;
    }

    /// <summary>What the loop said after the lines that every load writes.</summary>
    public static string[] AfterLoad(CapturedLog log) =>
        [
            .. log
                .Lines.Select(l => l.Text)
                .SkipWhile(l => !l.StartsWith("Configuration loaded", StringComparison.Ordinal))
                .Skip(1),
        ];

    private static MemoryBudget Budget { get; } = new(1L << 30);
    private static CpuSlots Slots { get; } = new(4);

    public LiveConfiguration Live { get; private set; } = null!;

    /// <summary>What the renderer, the reader and the loop use, around this source.</summary>
    public IVectorSources Sources { get; private set; } = null!;

    /// <summary>The answer of a table to the loop.</summary>
    public Func<LayerDefinition, CancellationToken, Task<LayerFacts>> Inspect { get; set; } = null!;

    /// <summary>The answer to a read.</summary>
    public Func<CancellationToken, IAsyncEnumerable<RawChunk>> Read { get; set; } = _ => SilentRig.Ends();

    /// <summary>Thrown by the disposal.</summary>
    public Exception? DisposalFails { get; set; }

    /// <summary>How often the connections of this configuration were closed.</summary>
    public int Disposals => Volatile.Read(ref _disposals);

    /// <summary>The layers that the loop asked, in order.</summary>
    public string[] Asked
    {
        get
        {
            lock (_asked)
            {
                return [.. _asked];
            }
        }
    }

    public IVectorSource Get(string name) => this;

    public ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct)
    {
        lock (_asked)
        {
            _asked.Add(layer.Name);
        }
        return new(Inspect(layer, ct));
    }

    public IAsyncEnumerable<RawChunk> ReadAsync(
        IReadOnlyList<LayerQuery> queries,
        IMemoryLease memory,
        CancellationToken ct
    ) => Read(ct);

    public DecodeResult Decode(RawChunk chunk, IMemoryLease memory) => new(new SilentRig.EmptyBatch(), 0);

    public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) => default;

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposals);
        return DisposalFails is { } error ? ValueTask.FromException(error) : ValueTask.CompletedTask;
    }
}
