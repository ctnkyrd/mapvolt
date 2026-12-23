using System.Collections.Immutable;
using Mapvolt.Config;
using Mapvolt.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>
/// Compiles the document against the databases, after the port is open. A table that does not fit then ends the
/// process with exit code 1, unless the document is a stored revision: then it takes only its layers away. A source that
/// does not answer stops nothing: the server is ready after this first round,
/// and the layers that it could not check are off and asked again until all of them can be drawn. A source that raised a
/// doubt, because a map or a check of it ended without an answer, is asked one question at once; a source that does
/// not answer that either has its maps refused until it answers.
/// </summary>
internal sealed partial class SnapshotLoader(
    ConfigurationDocument document,
    string label,
    IVectorSources sources,
    IProjection projection,
    ServerState state,
    Outcome outcome,
    Secrets secrets,
    IHostApplicationLifetime lifetime,
    ILogger<SnapshotLoader> logger,
    TextWriter errorStream,
    TimeSpan retry,
    TimeProvider? time = null,
    KeyFile? keys = null,
    long revision = SnapshotLoader.NotStored
) : IHostedService
{
    /// <summary>The number of everything that is not a stored revision. Stored numbers start at 1.</summary>
    public const long NotStored = 0;

    /// <summary>How long a source that does not answer is left alone, from the end of a round.</summary>
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(5);

    /// <summary>A table that does not fit waits for a person, so it is asked this many times less often.</summary>
    private const int SlowerForMisfits = 12;

    internal const int MostNamesInALine = 10;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Dictionary<string, string> _sourceOf = document.Layers.ToDictionary(
        l => l.Name,
        l => l.Source,
        StringComparer.Ordinal
    );
    private readonly ILookup<string, LayerDefinition> _layersOf = document.Layers.ToLookup(
        l => l.Source,
        StringComparer.Ordinal
    );
    private Task _running = Task.CompletedTask;

    // Of the last round. Only the loop uses them.
    private ImmutableArray<string> _unchecked = [];
    private string? _failure;

    // Of a snapshot that was compiled elsewhere: its warnings, null as soon as they are written, and then what they said
    // about each layer, until that layer is drawn.
    private ImmutableArray<ConfigurationError>? _adopted;
    private readonly Dictionary<string, HashSet<ConfigurationError>> _toldAtLoad = new(StringComparer.Ordinal);

    private readonly InspectionReport _inspections = new();

    // What was said about each layer that does not fit. The silence of its source changes nothing about that.
    private readonly Dictionary<string, string> _misfits = new(StringComparer.Ordinal);

    /// <summary>
    /// For a state that has its snapshot already: the loop goes on from there and asks these layers, which did not get an
    /// answer when it was compiled. Its first round begins with the lines of the load, so that they come after the switch
    /// and only if there is one. Call it before <see cref="StartAsync"/>.
    /// </summary>
    /// <param name="warnings">Those of the compile. They are written once, and the rounds do not repeat them.</param>
    public void Adopt(ImmutableArray<string> notChecked, ImmutableArray<ConfigurationError> warnings) =>
        (_unchecked, _adopted) = (notChecked, warnings);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // The port is open when this fires, and not before.
        lifetime.ApplicationStarted.Register(() => _running = Task.Run(RunAsync));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        await _running.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunAsync()
    {
        var ct = _stopping.Token;
        try
        {
            while (await TryRoundAsync(ct) is { } pause)
            {
                var ended = _time.GetTimestamp();
                await SleepAsync(pause, ended, ct);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The server is stopping, or this configuration was replaced. Its connections may close under the round, so
            // nothing that ends it now is an error.
        }
    }

    /// <summary>
    /// Sleeps for <paramref name="pause"/>, or until a doubt, whichever is first, but never less than the pace of the
    /// loop from the end of the last round: a thousand doubts in a second bring one question.
    /// </summary>
    private async Task SleepAsync(TimeSpan pause, long ended, CancellationToken ct)
    {
        using var woken = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var doubt = state.UntilDoubtAsync(woken.Token);
            if (pause == Timeout.InfiniteTimeSpan)
            {
                await doubt;
            }
            else
            {
                var finished = await Task.WhenAny(Task.Delay(pause, _time, woken.Token), doubt);
                if (finished != doubt)
                {
                    ct.ThrowIfCancellationRequested();
                    return;
                }
            }
        }
        finally
        {
            await woken.CancelAsync();
        }

        ct.ThrowIfCancellationRequested();
        var rest = retry - _time.GetElapsedTime(ended);
        if (rest > TimeSpan.Zero)
        {
            await Task.Delay(rest, _time, ct);
        }
    }

    /// <summary>
    /// One round. Returns the time until the next one, <see cref="Timeout.InfiniteTimeSpan"/> if only a doubt is to wake
    /// the loop; null: the loop ends.
    /// </summary>
    private async Task<TimeSpan?> TryRoundAsync(CancellationToken ct)
    {
        try
        {
            var pause = await RoundAsync(ct);
            _failure = null;
            return pause;
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            // A bug of ours, or a state of the database that we did not foresee. The server stays alive with what it
            // has, which everybody sees, instead of leaving in a loop of restarts.
            ReportFailure(error);
            return retry;
        }
    }

    private async Task<TimeSpan?> RoundAsync(CancellationToken ct)
    {
        var before = state.Current;
        if (before is not null && _adopted is { } warnings)
        {
            // Replaced or stopped before it said a word: then it says none, or a later configuration would come first.
            ct.ThrowIfCancellationRequested();
            _adopted = null; // first: if the log fails, the round is tried again, but not these lines
            TellAdopted(before, warnings);
        }
        var unexpected = before is null ? null : await AskSilentSourcesAsync(before, ct);
        if (before is not null)
        {
            InspectStaleLayersAgain(before);
        }

        // Beside the compile, so that the wait is not longer than the longer of the two.
        var keysRead = before is null ? WaitForKeysAsync(ct) : Task.CompletedTask;
        // Later rounds: the layers of a source that works. What waits for a silent source is not asked.
        var ask = before is null
            ? null
            : _unchecked.Where(name => state.Works(_sourceOf[name])).ToHashSet(StringComparer.Ordinal);
        var misfits = 0;
        if (ask is null or { Count: > 0 })
        {
            var result = await SnapshotCompiler.CompileActiveAsync(
                document,
                before?.Revision ?? revision, // an adopted snapshot has the number already
                sources,
                projection,
                ct,
                // Only of layers that are drawn. The old facts of one that is off would switch it on again.
                known: before?.Layers.ToDictionary(l => l.Key, l => l.Value.Facts, StringComparer.Ordinal),
                ask,
                _time
            );
            await keysRead;
            // A source may ignore its token. Nothing is said or changed for a configuration that was replaced.
            ct.ThrowIfCancellationRequested();

            if (before is not null)
            {
                Continue(before, result, ask!);
            }
            else
            {
                if (!Start(result))
                {
                    return null;
                }
            }

            // What was not asked, because its source is silent, is still to ask.
            _unchecked = ask is null
                ? result.Unchecked
                : [.. result.Unchecked.Union(_unchecked.Where(n => !ask.Contains(n)))];
            misfits = result.Misfits.Length;
        }

        // A question failed in a way that nobody foresaw, after the rest of the round was done.
        unexpected?.Throw();
        return _unchecked.Length > misfits || _layersOf.Any(source => !state.Works(source.Key)) ? retry
            : misfits > 0 ? retry * SlowerForMisfits
            : Timeout.InfiniteTimeSpan;
    }

    /// <summary>
    /// A read found that the table of a layer no longer fits its facts. The layer joins those that are asked again, and
    /// stays there until a round has asked it, also while its source is silent. A name that the snapshot does not draw
    /// is of no use.
    /// </summary>
    private void InspectStaleLayersAgain(Snapshot before)
    {
        foreach (var name in state.TakeStaleLayers())
        {
            if (before.Layers.ContainsKey(name) && !_unchecked.Contains(name))
            {
                _unchecked = _unchecked.Add(name);
                LayerStale(name);
            }
        }
    }

    /// <summary>
    /// The first snapshot waits for the first result of the file of keys, at most <see cref="KeyFile.FirstResultLimit"/>:
    /// a request that comes at once must not find a server that knows its clients but not its keys.
    /// </summary>
    private async Task WaitForKeysAsync(CancellationToken ct)
    {
        try
        {
            await (keys?.FirstResult ?? Task.CompletedTask).WaitAsync(KeyFile.FirstResultLimit, _time, ct);
        }
        catch (TimeoutException)
        {
            KeysNotRead((int)KeyFile.FirstResultLimit.TotalSeconds);
        }
    }

    /// <summary>The first round. False: the document does not fit, and the process ends.</summary>
    private bool Start(ActiveResult result)
    {
        foreach (var warning in result.Warnings.Except(result.Errors))
        {
            WarnedOfDocument(warning);
        }
        if (revision > NotStored)
        {
            // It was accepted before, so a table that changed since then takes only its layers away.
            ReportMisfits(result.Snapshot, result);
        }
        else if (result.Misfits.Length > 0)
        {
            // Nobody has accepted this document before, and the operator is still there to correct it.
            Refuse(result.Errors);
            return false;
        }

        var snapshot = result.Snapshot;
        // Before the server is ready: whoever waits for the line that says so has read all of the lines of the load.
        LoadLines(snapshot);
        ReportInspections(snapshot, _ => true, result.Warnings);
        state.Activate(snapshot);
        TellLoaded(snapshot);
        return true;
    }

    /// <summary>What <see cref="Start"/> writes, for a snapshot that is active already.</summary>
    private void TellAdopted(Snapshot snapshot, ImmutableArray<ConfigurationError> warnings)
    {
        foreach (var ofLayer in warnings.GroupBy(LayerOf, StringComparer.Ordinal))
        {
            _toldAtLoad[ofLayer.Key] = [.. ofLayer];
        }
        foreach (var warning in warnings)
        {
            WarnedOfDocument(warning);
        }
        LoadLines(snapshot);
        ReportInspections(snapshot, _ => true, warnings);
        TellLoaded(snapshot);
    }

    private void TellLoaded(Snapshot snapshot)
    {
        var layers = Counted(snapshot.Layers.Count + snapshot.Unavailable.Length, "layer", "layers");
        var off = snapshot.Unavailable.Length == 0 ? "" : $", {snapshot.Unavailable.Length:N0} of them unavailable";
        Loaded(layers + off, snapshot.Revision);
    }

    /// <summary>
    /// What the operator reads at each load of the document: the public layers, the file of keys, the keys whose client
    /// the document does not name, and plain HTTP while clients exist.
    /// </summary>
    private void LoadLines(Snapshot snapshot)
    {
        // The order of the document; a layer that is off still counts, because it is public as soon as it can be drawn.
        var all = new LayerDefinition?[snapshot.InOrder.Length + snapshot.Unavailable.Length];
        foreach (var off in snapshot.Unavailable)
        {
            all[off.Index] = off.Definition;
        }
        var drawn = snapshot.InOrder.GetEnumerator();
        for (var i = 0; i < all.Length; i++)
        {
            if (all[i] is null && drawn.MoveNext())
            {
                all[i] = drawn.Current.Definition;
            }
        }
        var open = all.Where(d => d!.Access.GetValueOrDefault(LayerDefinition.Public) != LayerRights.None).ToList();
        PublicLayers(
            open.Count == all.Length && all.Length > 0 ? "all"
                : open.Count == 0 ? "none"
                : Names(open.Select(d => d!.Name).ToList()),
            open.Count,
            all.Length
        );

        if (keys?.State is { } judged)
        {
            KeysRead(judged.Summary);
            string[] strangers =
            [
                .. judged
                    .Valid.Values.Select(e => e.Client)
                    .Where(c => !snapshot.Clients.Contains(c))
                    .Distinct()
                    .Order(StringComparer.Ordinal),
            ];
            if (strangers.Length > 0)
            {
                var count = judged.Valid.Values.Count(e => !snapshot.Clients.Contains(e.Client));
                KeysWithoutClient(Counted(count, "valid key", "valid keys"), Names(strangers));
            }
        }

        if (PlainHttpWarning(snapshot) is { } warning)
        {
            Warned(warning);
        }
    }

    /// <summary>The warning for a document with clients whose keys travel as plain text. Null: they do not.</summary>
    internal static string? PlainHttpWarning(Snapshot snapshot) =>
        snapshot.Clients.Count > 0 && snapshot.Server.PublicUrl is not { Scheme: "https" }
            ? "clients are named, but server.public_url is missing or does not start with https:, so access keys travel as plain text. Set public_url to an https address, or put a proxy with TLS in front."
            : null;

    /// <summary>
    /// A later round. It never ends the process, and it activates a snapshot only if something changed: Capabilities are
    /// kept as long as the snapshot is the same object.
    /// </summary>
    private void Continue(Snapshot before, ActiveResult result, IReadOnlySet<string> ask)
    {
        var after = KeepExtents(before, result.Snapshot);
        // New facts of a layer that is drawn before and after, which Capabilities and maps show, are news too.
        var changed = ask.Any(name =>
            before.Layers.TryGetValue(name, out var old)
            && after.Layers.TryGetValue(name, out var now)
            && !SameFacts(old.Facts, now.Facts)
        );
        if (changed || !ReasonsOf(before).SequenceEqual(ReasonsOf(after)))
        {
            state.Activate(after);
        }

        // Warnings about sources count only the layers of this round, so they are not repeated here.
        ReportMisfits(after, result);
        // A layer that was not asked, or got no answer, has old facts. Their warnings are no news.
        var unanswered = result.Unchecked.ToHashSet(StringComparer.Ordinal);
        ReportInspections(after, name => ask.Contains(name) && !unanswered.Contains(name), []);
        string[] back = [.. before.Unavailable.Select(l => l.Definition.Name).Where(after.Layers.ContainsKey)];
        if (back.Length > 0)
        {
            Returned(Counted(back.Length, "layer", "layers"), Names(back));
        }

        static IEnumerable<(int, string)> ReasonsOf(Snapshot snapshot) =>
            snapshot.Unavailable.Select(l => (l.Index, l.Reason));
    }

    /// <summary>The warnings of the tables of these layers that were not said before, see <see cref="InspectionReport"/>.</summary>
    private void ReportInspections(
        Snapshot snapshot,
        Func<string, bool> answered,
        ImmutableArray<ConfigurationError> written
    )
    {
        foreach (var line in _inspections.Lines(snapshot, answered, written))
        {
            Warned(line);
        }
    }

    /// <summary>One line for each error of a layer that did not fail this way before, or one for all if they are many.</summary>
    private void ReportMisfits(Snapshot after, ActiveResult result)
    {
        foreach (var name in _misfits.Keys.Where(after.Layers.ContainsKey).ToList())
        {
            _misfits.Remove(name);
        }
        foreach (var name in _toldAtLoad.Keys.Where(after.Layers.ContainsKey).ToList())
        {
            _toldAtLoad.Remove(name); // the same fault later is a new one
        }

        // The names are complete, the texts end at a limit. A layer without a text is news only if its name is.
        var errors = result.Errors.ToLookup(LayerOf, StringComparer.Ordinal);
        var news = new List<string>();
        foreach (var name in result.Misfits)
        {
            var text = string.Join('\n', errors[name].Select(e => ConfigFile.Line(label, e)));
            var isKnown = _misfits.TryGetValue(name, out var known);
            var isTold =
                !isKnown
                && text != ""
                && _toldAtLoad.TryGetValue(name, out var told)
                && told.IsSupersetOf(errors[name]);
            if ((!isKnown && !isTold) || (isKnown && known != text && known != "" && text != ""))
            {
                news.Add(name);
            }
            if (!isKnown || text != "")
            {
                _misfits[name] = text;
            }
        }

        if (news.Count > MostNamesInALine || news.Any(name => !errors.Contains(name)))
        {
            DoNotFit(Counted(news.Count, "layer does", "layers do"), Names(news));
            return;
        }
        foreach (var error in news.SelectMany(name => errors[name]))
        {
            WarnedOfDocument(error);
        }
    }

    /// <summary>From <c>layers.lakes.filter.cls</c>. The name of a layer has no dot.</summary>
    private static string LayerOf(ConfigurationError error) =>
        error.Path.Split('.') is ["layers", var name, ..] ? name : "";

    private static string Names(IReadOnlyCollection<string> names) =>
        string.Join(", ", names.Take(MostNamesInALine))
        + (names.Count > MostNamesInALine ? $" and {names.Count - MostNamesInALine:N0} more" : "");

    /// <summary>A layer that is off keeps the extent that it had, so that a client can still find it.</summary>
    private static Snapshot KeepExtents(Snapshot before, Snapshot after)
    {
        var extents = before.Unavailable.ToDictionary(l => l.Definition.Name, l => l.Extent, StringComparer.Ordinal);
        return after with
        {
            Unavailable =
            [
                .. after.Unavailable.Select(l =>
                    extents.GetValueOrDefault(l.Definition.Name) is { } extent ? l with { Extent = extent } : l
                ),
            ],
        };
    }

    private void ReportFailure(Exception error)
    {
        var text = $"{error.GetType()}: {error.Message}";
        if (text == _failure)
        {
            return; // one line for each event, none for each round
        }
        _failure = text;
        if (state.IsReady)
        {
            NotChecked(error, (int)retry.TotalSeconds);
        }
        else
        {
            Failed(error, (int)retry.TotalSeconds);
        }
    }

    private void Refuse(ImmutableArray<ConfigurationError> errors)
    {
        foreach (var refused in errors)
        {
            try
            {
                var line = KeyMask.Of(ConfigFile.Line(label, refused));
                errorStream.WriteLine(secrets.Clean(line, ConfigFile.Place(label, refused)));
            }
            catch (Exception error)
                when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // The stream is closed or its disk is full, and the process has to end all the same.
                WarnedOfDocument(refused);
            }
        }
        Refused(Counted(errors.Length, "error", "errors"));
        outcome.Fail();
        lifetime.StopApplication();
    }

    [LoggerMessage(LogLevel.Information, "Configuration loaded: {Layers}, revision {Revision}. The server is ready.")]
    private partial void Loaded(string layers, long revision);

    [LoggerMessage(LogLevel.Information, "Public layers: {Names} ({Open} of {All})")]
    private partial void PublicLayers(string names, int open, int all);

    [LoggerMessage(LogLevel.Information, "keys read: {Summary}")]
    private partial void KeysRead(string summary);

    [LoggerMessage(
        LogLevel.Warning,
        "keys: {Keys} belong to clients that this configuration does not name: {Clients}. They work again if a client of that name returns."
    )]
    private partial void KeysWithoutClient(string keys, string clients);

    [LoggerMessage(LogLevel.Warning, "Configuration: {Warning}")]
    private partial void Warned(string warning);

    /// <summary>A warning or an error that has its place in the document.</summary>
    private void WarnedOfDocument(ConfigurationError error) => WarnedAt(ConfigFile.Place(label, error), error.Message);

    [LoggerMessage(LogLevel.Warning, "Configuration: {Place}{Warning}")]
    private partial void WarnedAt(OperatorText place, string warning);

    [LoggerMessage(
        LogLevel.Warning,
        "The file of keys gave no result in {Seconds} s. The server starts, and no key is valid until the file can be read."
    )]
    private partial void KeysNotRead(int seconds);

    [LoggerMessage(LogLevel.Warning, "Configuration: {Layers} not fit the database any more: {Names}.")]
    private partial void DoNotFit(string layers, string names);

    [LoggerMessage(
        LogLevel.Information,
        "Layer {Layer} no longer fits what was known of its table. It is inspected again."
    )]
    private partial void LayerStale(string layer);

    [LoggerMessage(LogLevel.Information, "{Layers} can be drawn now: {Names}.")]
    private partial void Returned(string layers, string names);

    [LoggerMessage(
        LogLevel.Error,
        "The configuration could not be compiled. The server is not ready. Trying again in {Seconds} s."
    )]
    private partial void Failed(Exception error, int seconds);

    [LoggerMessage(
        LogLevel.Error,
        "The layers that are off could not be checked. The server keeps its configuration. Trying again in {Seconds} s."
    )]
    private partial void NotChecked(Exception error, int seconds);

    [LoggerMessage(
        LogLevel.Critical,
        "The configuration does not fit the database: {Errors}, listed on the error stream. Stopping."
    )]
    private partial void Refused(string errors);

    internal static string Counted(int count, string one, string many) => $"{count:N0} {(count == 1 ? one : many)}";
}
