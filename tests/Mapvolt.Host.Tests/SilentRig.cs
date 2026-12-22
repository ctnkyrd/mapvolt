using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Mapvolt.Projection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mapvolt.Host.Tests;

/// <summary>
/// Fake tables of the sources city and land behind <see cref="ObservedSources"/>, wired as the host wires them: the
/// loader and the maps go through the same <see cref="ObservedSources"/> and the same <see cref="ServerState"/>. The
/// clock moves only when a test moves it. A question of the loader is an inspection whose layer has an extent: no layer
/// of <see cref="LoopRig.Document"/> has one, so only a question fills it in.
/// </summary>
internal sealed class SilentRig : IVectorSources, IAsyncDisposable
{
    /// <summary>The text of a read or an inspection that got no answer, as the PostGIS source writes it.</summary>
    public const string NoAnswer = "Source city: the database does not answer. Try again later.";

    private static readonly ClosedFormProjection _projection = new();

    private readonly ApplicationLifetime _life = new(NullLogger<ApplicationLifetime>.Instance);
    private readonly ConcurrentQueue<Inspection> _inspections = new();
    private readonly ConcurrentDictionary<string, int> _reads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Table> _tables = new(StringComparer.Ordinal);
    private SnapshotLoader? _loader;

    private SilentRig(TimeSpan patience) => Observed = new ObservedSources(this, State, patience, Clock);

    public ManualClock Clock { get; } = new();
    public ServerState State { get; } = new();
    public Outcome Outcome { get; } = new();

    /// <summary>What the loader and the maps use, around this rig.</summary>
    public IVectorSources Observed { get; }

    public CapturedLog Log { get; } = new();

    /// <summary>The answer of a table to an inspection, of the loader or of a question.</summary>
    public Func<LayerDefinition, CancellationToken, Task<LayerFacts>> Inspect { get; set; } = (l, _) => LoopRig.Fits(l);

    /// <summary>The answer of a source to a read, by the name of the source.</summary>
    public Func<string, CancellationToken, IAsyncEnumerable<RawChunk>> Read { get; set; } = (_, _) => Ends();

    /// <summary>Seconds on the clock.</summary>
    public double Now => TimeSpan.FromTicks(Clock.GetTimestamp()).TotalSeconds;

    public Inspection[] Inspections => [.. _inspections];

    /// <summary>The questions to a source, in order.</summary>
    public Inspection[] Questions(string source = "city") =>
        [.. _inspections.Where(i => i.IsQuestion && i.Source == source)];

    /// <summary>The times of the questions to a source.</summary>
    public double[] AskedAt(string source = "city") => [.. Questions(source).Select(q => q.At)];

    /// <summary>How often the inner source was asked to read, also if the read never began.</summary>
    public int ReadsOf(string source) => _reads.GetValueOrDefault(source);

    /// <summary>The loader runs with <see cref="Observed"/> as its sources; returns when the server is ready.</summary>
    /// <param name="patience">For <see cref="ObservedSources"/>: how long a read may wait before its cancellation counts.</param>
    public static async Task<SilentRig> StartAsync(
        string document = LoopRig.Document,
        TimeSpan? patience = null,
        Func<LayerDefinition, CancellationToken, Task<LayerFacts>>? inspect = null,
        IProjection? projection = null
    )
    {
        var parsed = ConfigurationDocument.Parse(document);
        Assert.True(parsed.IsValid, "The document is refused:\n" + string.Join("\n", parsed.Errors));
        var rig = new SilentRig(patience ?? TimeSpan.FromSeconds(1));
        rig.Inspect = inspect ?? rig.Inspect;
        var loggers = new LoggerFactory([rig.Log]);
        rig._loader = new SnapshotLoader(
            parsed.Document!,
            "m.yaml",
            rig.Observed,
            projection ?? _projection,
            rig.State,
            rig.Outcome,
            Secrets.None,
            rig._life,
            loggers.CreateLogger<SnapshotLoader>(),
            TextWriter.Null,
            SnapshotLoader.RetryEvery,
            rig.Clock
        );
        await rig._loader.StartAsync(TestContext.Current.CancellationToken);
        rig._life.NotifyStarted();
        // The line ends the first round; the loop takes the time of its end at once after it.
        await LoopRig.UntilAsync(
            () => rig.Log.Lines.Any(l => l.Text.StartsWith("Configuration loaded", StringComparison.Ordinal)),
            "the first round"
        );
        await SettleAsync();
        return rig;
    }

    /// <summary>No loader: the snapshot of the document, with all its layers drawn, is active.</summary>
    public static async Task<SilentRig> ActiveAsync(TimeSpan? patience = null)
    {
        var rig = new SilentRig(patience ?? TimeSpan.FromSeconds(1));
        await using var load = await LoadRig.StartAsync(LoopRig.Document);
        rig.State.Activate(load.State.Current!);
        Assert.Equal(["lakes", "parks", "roads"], rig.State.Current!.Layers.Keys.Order(StringComparer.Ordinal));
        return rig;
    }

    /// <summary>
    /// Gives work on other threads a moment, before a test checks that something did not happen. A test that expects
    /// something waits for it instead, with <see cref="LoopRig.UntilAsync"/>.
    /// </summary>
    public static Task SettleAsync() => Task.Delay(30, TestContext.Current.CancellationToken);

    /// <summary>
    /// Until the loop sleeps on the clock for its next round: after a refusal, or after a doubt within 5 s of the last
    /// round, its next round is at most 5 s away. A question waits on its limit, which is longer than 5 s.
    /// </summary>
    public Task RestAsync() =>
        LoopRig.UntilAsync(
            () => Clock.Waits.Any(w => w > TimeSpan.Zero && w <= SnapshotLoader.RetryEvery),
            "the loop sleeps until its next round"
        );

    /// <summary>Until the question that runs waits on its limit.</summary>
    public Task UntilQuestionWaitsAsync(TimeSpan limit) =>
        LoopRig.UntilAsync(() => Clock.Waits.Contains(limit), $"the question waits on its limit of {limit}");

    /// <summary>
    /// Moves the clock second by second, at most <paramref name="seconds"/>, until <paramref name="done"/>, for a test
    /// that does not care in which second it happens.
    /// </summary>
    public async Task PassUntilAsync(Func<bool> done, int seconds, string what)
    {
        for (var i = 0; i < seconds && !done(); i++)
        {
            Clock.Advance(TimeSpan.FromSeconds(1));
            await SettleAsync();
        }
        await LoopRig.UntilAsync(done, what);
    }

    /// <summary>Moves the clock second by second and lets the loop work after each second.</summary>
    public async Task StepAsync(int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            Clock.Advance(TimeSpan.FromSeconds(1));
            await SettleAsync();
        }
    }

    /// <summary>
    /// A map as the engine reads it: one batch with the given layers, which share one source. Returns how the read
    /// ended: null after the last chunk, otherwise the exception.
    /// </summary>
    public async Task<Exception?> MapAsync(string[] layers, CancellationToken ct)
    {
        var compiled = layers.Select(name => State.Current!.Layers[name]).ToArray();
        LayerQuery[] queries =
        [
            .. compiled.Select(l => new LayerQuery(l, QueryPurpose.Map, null, null, null, 10_000, 0, null)),
        ];
        try
        {
            await foreach (var chunk in Observed.Get(compiled[0].Definition.Source).ReadAsync(queries, null!, ct))
            {
                chunk.Dispose();
            }
            return null;
        }
        catch (Exception error)
        {
            return error;
        }
    }

    /// <summary>A map of one layer, which the test ends if it never ends by itself.</summary>
    public Task<Exception?> MapAsync(string layer) => MapAsync([layer], TestContext.Current.CancellationToken);

    /// <summary>A read that the client leaves after <paramref name="seconds"/> of the clock, before a chunk came.</summary>
    public async Task<Exception?> LeftAfterAsync(string layer, double seconds)
    {
        using var client = new CancellationTokenSource();
        var map = MapAsync([layer], client.Token);
        Clock.Advance(TimeSpan.FromSeconds(seconds));
        await client.CancelAsync();
        return await map;
    }

    // ---- answers of a source

    public static async IAsyncEnumerable<RawChunk> Ends()
    {
        await Task.Yield();
        yield break;
    }

    public static async IAsyncEnumerable<RawChunk> Answers()
    {
        await Task.Yield();
        yield return new EmptyChunk();
    }

    /// <summary>Packets are swallowed: nothing comes until the token ends the read.</summary>
    public static async IAsyncEnumerable<RawChunk> Hangs([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        yield break;
    }

    public static async IAsyncEnumerable<RawChunk> Throws(Exception error)
    {
        await Task.Yield();
        throw error;
#pragma warning disable CS0162 // an iterator needs a yield
        yield break;
#pragma warning restore CS0162
    }

    /// <summary>The source got no answer: no SQLSTATE, as the driver gives it for a broken or a silent connection.</summary>
    public static MapvoltException Silent() => new(ErrorKind.SourceUnavailable, NoAnswer, new IOException("reset"));

    /// <summary>An error with an SQLSTATE: the database itself answered.</summary>
    public static MapvoltException Answered(ErrorKind kind, string sqlState) =>
        new(kind, $"Source city: the database reported {sqlState}.", new Sql(sqlState));

    /// <summary>An inspection that never ends, also not when its token does.</summary>
    public static Task<LayerFacts> IgnoresToken(LayerDefinition _, CancellationToken __) =>
        new TaskCompletionSource<LayerFacts>().Task;

    /// <summary>An inspection that ends only with its token.</summary>
    public static async Task<LayerFacts> UntilCancelled(LayerDefinition _, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        throw new InvalidOperationException("not reached");
    }

    public static Task<LayerFacts> Fails(Exception error) => Task.FromException<LayerFacts>(error);

    /// <summary>The loop must end within a second, whatever a source does.</summary>
    public Task StopWithinASecondAsync() => _loader!.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(1));

    public IVectorSource Get(string name) => _tables.GetOrAdd(name, n => new Table(this, n));

    public async ValueTask DisposeAsync()
    {
        if (_loader is not null)
        {
            await _loader.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    internal sealed record Inspection(string Layer, string Source, bool IsQuestion, double At);

    /// <summary>A driver exception with a state, like <c>PostgresException</c>.</summary>
    internal sealed class Sql(string? state) : DbException($"SQLSTATE {state}")
    {
        public override string? SqlState => state;
    }

    /// <summary>The last chunk of a layer, without rows.</summary>
    internal sealed class EmptyChunk : RawChunk
    {
        [SetsRequiredMembers]
        public EmptyChunk(int layer = 0) => (Layer, Sequence, Count, IsLast, Encoding) = (layer, 0, 0, true, default);

        public override ReadOnlySpan<int> Offsets => [0];
        public override ReadOnlySpan<byte> Data => [];
        public override ReadOnlySpan<int> Rules => [];
        public override ReadOnlySpan<UInt128> Keys => [];

        public override bool TryValue(int row, int column, out ReadOnlySpan<byte> text)
        {
            text = default;
            return false;
        }

        public override void Dispose() { }
    }

    /// <summary>What an <see cref="EmptyChunk"/> decodes to.</summary>
    internal sealed class EmptyBatch : GeometryBatch
    {
        public override int FeatureCount => 0;
        public override ReadOnlySpan<int> SourceRow => [];
        public override ReadOnlySpan<GeometryKind> Kinds => [];
        public override ReadOnlySpan<int> Rules => [];
        public override ReadOnlySpan<int> FirstPart => [0];
        public override ReadOnlySpan<int> FirstRing => [0];
        public override ReadOnlySpan<int> FirstVertex => [0];
        public override ReadOnlySpan<double> Xy => [];

        public override void Dispose() { }
    }

    private sealed class Table(SilentRig rig, string source) : IVectorSource
    {
        public ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct)
        {
            rig._inspections.Enqueue(new(layer.Name, layer.Source, layer.Extent is not null, rig.Now));
            return new(rig.Inspect(layer, ct));
        }

        public IAsyncEnumerable<RawChunk> ReadAsync(
            IReadOnlyList<LayerQuery> queries,
            IMemoryLease memory,
            CancellationToken ct
        )
        {
            rig._reads.AddOrUpdate(source, 1, (_, n) => n + 1);
            return rig.Read(source, ct);
        }

        public DecodeResult Decode(RawChunk chunk, IMemoryLease memory) => throw new NotSupportedException();

        public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) => default;
    }
}

/// <summary>Every line of every logger, with its exception.</summary>
internal sealed class CapturedLog : ILoggerProvider
{
    private readonly ConcurrentQueue<(LogLevel Level, string Category, string Text, Exception? Error)> _lines = new();

    public (LogLevel Level, string Category, string Text, Exception? Error)[] Lines => [.. _lines];

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose() { }

    private sealed class Logger(CapturedLog log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => log._lines.Enqueue((logLevel, category, formatter(state, exception), exception));
    }
}
