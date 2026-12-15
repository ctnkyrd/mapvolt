using System.Collections.Frozen;
using System.Reflection;
using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Mapvolt.Projection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The start of the server, as <see cref="SnapshotLoader"/> does it, with a file of keys whose lines go to the same log.
/// No document can name clients yet. So a test that needs them gives the loader a function that adds clients and rights
/// to every snapshot that it compiles, before it activates one. That function is the one seam these tests assume: an
/// optional last parameter of the constructor, which the host never uses and the first host change after documents
/// name clients removes. It is found by reflection so that the tests build before it exists.
/// </summary>
internal sealed class LoadRig : IAsyncDisposable
{
    private readonly ApplicationLifetime _life = new(NullLogger<ApplicationLifetime>.Instance);
    private readonly LoopRig _sources;
    private SnapshotLoader? _loader;

    private LoadRig(LoopRig sources) => _sources = sources;

    public ManualClock Clock { get; } = new();
    public ServerState State { get; } = new();

    /// <summary>Every line of the loader and of the file of keys, in order.</summary>
    public Logs Logs { get; } = new();

    public KeyRig? Keys { get; private set; }

    /// <summary>How many lines were logged before the loader started: the lines of the file of keys alone.</summary>
    public int Before { get; private set; }

    /// <summary>The lines from the start of the loader on.</summary>
    public (LogLevel Level, string Text)[] Lines => Logs.Lines[Before..];

    public string[] Warnings => [.. Lines.Where(l => l.Level == LogLevel.Warning).Select(l => l.Text)];

    public Func<LayerDefinition, Task<LayerFacts>> Answer
    {
        set => _sources.Answer = value;
    }

    /// <summary>Starts the loader and waits until the configuration is loaded.</summary>
    /// <param name="keys">The content of the file of keys, which applies before the start; null: no file.</param>
    /// <param name="restrict">Gives the compiled snapshots clients and rights; null: the loader as it is.</param>
    public static async Task<LoadRig> StartAsync(
        string document,
        string? keys = null,
        Func<Snapshot, Snapshot>? restrict = null,
        Func<LayerDefinition, Task<LayerFacts>>? answer = null,
        bool keepRunning = false
    )
    {
        var rig = new LoadRig(new LoopRig(answer ?? LoopRig.Fits, document));
        var loggers = new LoggerFactory([new Provider(rig.Logs)]);
        if (keys is not null)
        {
            rig.Keys = new KeyRig(k => new KeyFile(KeyRig.Path, k.Files, rig.Clock, loggers.CreateLogger<KeyFile>()));
            rig.Keys.Files.Then(ScriptedFiles.Text(keys));
            rig.Keys.File.Check();
            rig.Keys.File.Check();
            Assert.True(rig.Keys.File.FirstResult.IsCompleted, "The file of keys gave no first result.");
        }
        rig.Before = rig.Logs.Lines.Length;

        var parsed = ConfigurationDocument.Parse(document).Document!;
        var logger = loggers.CreateLogger<SnapshotLoader>();
        var (projection, outcome, pace) = (new ClosedFormProjection(), new Outcome(), SnapshotLoader.RetryEvery);
        rig._loader = restrict is null
            ? new SnapshotLoader(
                parsed,
                "m.yaml",
                rig._sources,
                projection,
                rig.State,
                outcome,
                Secrets.None,
                rig._life,
                logger,
                TextWriter.Null,
                pace,
                rig.Clock,
                rig.Keys?.File
            )
            : WithClients(
                [
                    parsed,
                    "m.yaml",
                    rig._sources,
                    projection,
                    rig.State,
                    outcome,
                    Secrets.None,
                    rig._life,
                    logger,
                    TextWriter.Null,
                    pace,
                    rig.Clock,
                    rig.Keys?.File,
                ],
                restrict
            );
        var loader = rig._loader;
        await loader.StartAsync(TestContext.Current.CancellationToken);
        rig._life.NotifyStarted();
        await LoopRig.UntilAsync(
            () => rig.Lines.Any(l => l.Text.StartsWith("Configuration loaded", StringComparison.Ordinal)),
            "the configuration is loaded"
        );
        // The round may write lines after that one. A loader that stops ends its round first; one that keeps running
        // has ended its round when it rests.
        if (keepRunning)
        {
            await rig.RestAsync();
        }
        else
        {
            await loader.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        }
        return rig;
    }

    private static SnapshotLoader WithClients(object?[] arguments, Func<Snapshot, Snapshot> restrict)
    {
        Type[] parameters =
        [
            typeof(ConfigurationDocument),
            typeof(string),
            typeof(IVectorSources),
            typeof(IProjection),
            typeof(ServerState),
            typeof(Outcome),
            typeof(Secrets),
            typeof(IHostApplicationLifetime),
            typeof(ILogger<SnapshotLoader>),
            typeof(TextWriter),
            typeof(TimeSpan),
            typeof(TimeProvider),
            typeof(KeyFile),
            typeof(Func<Snapshot, Snapshot>),
        ];
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var constructor = typeof(SnapshotLoader).GetConstructor(Any, parameters);
        Assert.True(
            constructor is not null,
            "SnapshotLoader needs, until a document can name clients, an internal, optional last constructor parameter "
                + "Func<Snapshot, Snapshot>? that it applies to every snapshot it compiles, before it activates it. "
                + "MapvoltHost.Build passes null."
        );
        return (SnapshotLoader)constructor.Invoke([.. arguments, restrict]);
    }

    /// <summary>
    /// Moves the clock to the next round of a loader that keeps running, waits for the line of that round, and stops the
    /// loader, which ends that round first.
    /// </summary>
    public async Task LastRoundAsync(string line)
    {
        Clock.Advance(SnapshotLoader.RetryEvery);
        await LoopRig.UntilAsync(() => Lines.Any(l => l.Text.Contains(line, StringComparison.Ordinal)), line);
        await _loader!.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>Until the loop sleeps until its next round. Only a round waits for 30 s, the limit of a round.</summary>
    private Task RestAsync() =>
        LoopRig.UntilAsync(
            () => Clock.Waits.Contains(SnapshotLoader.RetryEvery) && !Clock.Waits.Contains(TimeSpan.FromSeconds(30)),
            "the loader rests"
        );

    /// <summary>The clients, and for each named layer its rights; a layer not named keeps what it has.</summary>
    public static Func<Snapshot, Snapshot> Restrict(
        string[] clients,
        params (string Layer, (string Who, LayerRights What)[] Access)[] layers
    )
    {
        var access = layers.ToDictionary(l => l.Layer, l => l.Access, StringComparer.Ordinal);
        LayerDefinition Change(LayerDefinition d) =>
            access.TryGetValue(d.Name, out var rights)
                ? d with
                {
                    Access = rights.ToFrozenDictionary(r => r.Who, r => r.What, StringComparer.Ordinal),
                }
                : d;
        return snapshot =>
        {
            CompiledLayer[] drawn = [.. snapshot.InOrder.Select(l => l with { Definition = Change(l.Definition) })];
            return snapshot with
            {
                InOrder = [.. drawn],
                Layers = drawn.ToFrozenDictionary(l => l.Definition.Name, StringComparer.Ordinal),
                Unavailable = [.. snapshot.Unavailable.Select(l => l with { Definition = Change(l.Definition) })],
                Clients = clients.ToFrozenSet(StringComparer.Ordinal),
            };
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (_loader is not null)
        {
            await _loader.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        }
        Keys?.Dispose();
    }

    private sealed class Provider(Logs logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => logs;

        public void Dispose() { }
    }
}
