using System.Collections.Frozen;
using System.Collections.Immutable;
using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Engine;
using Mapvolt.Render;
using Mapvolt.Sources.PostGis;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>
/// The only place where a configuration is wired, the first one and each that replaces it. Two steps, because a new
/// document is compiled between them and gets its number only when it is stored. What the factory is given is shared by all
/// configurations, so there is never a second memory budget.
/// </summary>
internal sealed class ConfigurationFactory(
    IProjection projection,
    Secrets secrets,
    MemoryBudget budget,
    CpuSlots slots,
    Outcome outcome,
    IHostApplicationLifetime lifetime,
    ILogger<SnapshotLoader> logger,
    KeyFile? keys = null
)
{
    private static readonly TimeSpan MostPatience = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The configuration that the server starts with. Its loop compiles the document after the port is open. Without a
    /// document there is nothing to compile and nothing to wait for, so it is ready at once.
    /// </summary>
    /// <param name="stored">False: the document is that of <c>--config</c>.</param>
    /// <exception cref="StartupRefusedException">Not <paramref name="stored"/>, and a source has no usable connection.</exception>
    public LiveConfiguration First(StartChoice choice, bool stored)
    {
        var document = choice.Document;
        var file = stored ? null : choice.Label;
        var ready = Prepare(document, stored, choice.Label);
        if (choice.IsUnreadable)
        {
            ready.State.MarkUnreadable(); // alive, and never ready
            return Complete(ready, choice.Facts, null, compiles: false);
        }
        if (!stored || choice.Revision > SnapshotLoader.NotStored)
        {
            return Complete(ready, choice.Facts, null, file: file);
        }
        var empty = new Snapshot(
            SnapshotLoader.NotStored,
            document.Digest,
            document.Server,
            [.. SnapshotCompiler.OfferedCrs.Select(projection.Resolve)],
            [],
            FrozenDictionary<string, CompiledLayer>.Empty
        );
        return Complete(ready, choice.Facts, new Compiled(empty, [], []), compiles: false);
    }

    /// <summary>
    /// The first step: the pools, which open no connection yet, and the state that learns from their answers. The caller
    /// owns the result until <see cref="Complete"/> has returned.
    /// </summary>
    /// <param name="stored">
    /// True: a source without a usable connection is a source that is down. False: it refuses the document.
    /// </param>
    /// <param name="label">What the lines of such a refusal begin with.</param>
    /// <exception cref="StartupRefusedException">Only without <paramref name="stored"/>.</exception>
    public PreparedConfiguration Prepare(ConfigurationDocument document, bool stored = true, string label = "") =>
        Prepare(document, stored, label, CancellationToken.None);

    /// <summary>
    /// <see cref="Prepare(ConfigurationDocument, bool, string)"/> of a stored document, for a caller that may give up: a
    /// document may have thousands of sources, and the token is looked at before each.
    /// </summary>
    public PreparedConfiguration PrepareUntil(ConfigurationDocument document, CancellationToken ct) =>
        Prepare(document, stored: true, label: "", ct);

    private PreparedConfiguration Prepare(
        ConfigurationDocument document,
        bool stored,
        string label,
        CancellationToken ct
    )
    {
        var limits = document.Server.Limits;
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        var pools = SourceSet.Create(document, stored, label, source => new PostGisSources(
            [source],
            reference => Resolve(source.Name, reference),
            projection,
            PostGisLimits.From(limits)
        ));
        var state = new ServerState { Keys = keys };
        // A read that is cancelled after this long without a first chunk is a doubt: a silent database ends a read only
        // at its deadline.
        var patience = limits.Deadline / 2 < MostPatience ? limits.Deadline / 2 : MostPatience;
        return new PreparedConfiguration(
            document,
            state,
            new ObservedSources(pools, state, patience),
            pools,
            texts.ToFrozenDictionary(StringComparer.Ordinal)
        );

        // Read once for its use, and hidden before anything can use it: a file that changes between two reads would
        // otherwise give a password that the log does not know.
        string? Resolve(string name, string reference)
        {
            ct.ThrowIfCancellationRequested();
            var text = ConnectionReference.Resolve(reference);
            if (!string.IsNullOrWhiteSpace(text))
            {
                secrets.Add(text);
                texts[name] = text;
            }
            return text;
        }
    }

    /// <summary>
    /// The second step. It opens nothing. The result owns the connections from here on; if this throws, the caller still
    /// does.
    /// </summary>
    /// <param name="stored">
    /// The stored revision that the document is, as the store gave it. Its number is that of the snapshot, which was
    /// compiled before the number was known, and lines about the document begin with it. Null: it is none.
    /// </param>
    /// <param name="compiled">The loop goes on from there. Null: it compiles the first snapshot itself.</param>
    /// <param name="compiles">False: there is nothing to compile, so there is no loop.</param>
    /// <param name="file">The file of <c>--config</c>, with which lines about the document begin then.</param>
    public LiveConfiguration Complete(
        PreparedConfiguration ready,
        RevisionFacts? stored,
        Compiled? compiled,
        bool compiles = true,
        string? file = null
    )
    {
        var (document, state, sources) = (ready.Document, ready.State, ready.Sources);
        var revision = stored?.Number ?? SnapshotLoader.NotStored;
        var label = file ?? (stored is null ? "" : $"revision {revision}");
        state.Facts = stored;
        if (compiled is not null)
        {
            state.Activate(compiled.Snapshot with { Revision = revision });
        }
        var loop = compiles
            ? new SnapshotLoader(
                document,
                label,
                sources,
                projection,
                state,
                outcome,
                secrets,
                lifetime,
                logger,
                Console.Error,
                SnapshotLoader.RetryEvery,
                TimeProvider.System,
                keys,
                revision
            )
            : null;
        if (compiled is not null)
        {
            loop?.Adopt(compiled.NotChecked, compiled.Warnings);
        }
        // Maps and pages share the connections.
        return new LiveConfiguration(
            document,
            state,
            new MapRenderer(sources, projection, new SkiaRasterizer(), new PngEncoder(), budget, slots),
            new FeatureReader(sources, projection, budget, slots),
            loop,
            ready,
            ready.Connections,
            ready.EndedAsync
        );
    }
}

/// <summary>
/// What a compile gave, as a whole: a snapshot alone would leave layers that nobody asks again, and warnings that nobody
/// writes.
/// </summary>
/// <param name="NotChecked">The layers that got no answer. The loop asks them again.</param>
/// <param name="Warnings">For the lines of the load.</param>
internal sealed record Compiled(
    Snapshot Snapshot,
    ImmutableArray<string> NotChecked,
    ImmutableArray<ConfigurationError> Warnings
);

/// <summary>A document with its connections, before it has a number. Who does not complete it disposes it.</summary>
internal sealed class PreparedConfiguration(
    ConfigurationDocument document,
    ServerState state,
    IVectorSources sources,
    SourceSet pools,
    FrozenDictionary<string, string> connections
) : IAsyncDisposable
{
    public ConfigurationDocument Document => document;

    public ServerState State => state;

    /// <summary>Compile with these: the state then knows which of them are silent.</summary>
    public IVectorSources Sources => sources;

    /// <inheritdoc cref="LiveConfiguration.Connections"/>
    public FrozenDictionary<string, string> Connections => connections;

    /// <inheritdoc cref="SourceSet.Unusable"/>
    public IEnumerable<string> Unusable => pools.Unusable;

    public ValueTask DisposeAsync() => pools.DisposeAsync();

    /// <inheritdoc cref="SourceSet.EndedAsync"/>
    public Task EndedAsync() => pools.EndedAsync();
}
