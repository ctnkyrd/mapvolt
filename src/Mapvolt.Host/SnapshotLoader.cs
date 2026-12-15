using System.Collections.Immutable;
using Mapvolt.Config;
using Mapvolt.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>
/// Compiles the document against the databases, after the port is open. A table that does not fit then ends the
/// process with exit code 1. A source that does not answer stops nothing: the server is ready after this first round,
/// and the layers that it could not check are off and asked again until all of them can be drawn.
/// </summary>
internal sealed partial class SnapshotLoader(
    ConfigurationDocument document,
    string file,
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
    Func<Snapshot, Snapshot>? restrict = null // a test seam until a document can name clients; the host passes null
) : IHostedService
{
    /// <summary>Document of the first start. The revision store of package 8 brings the others.</summary>
    public const long FirstRevision = 1;

    /// <summary>How long a source that does not answer is left alone, from the end of a round.</summary>
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(5);

    /// <summary>A table that does not fit waits for a person, so it is asked this many times less often.</summary>
    private const int SlowerForMisfits = 12;

    private const int MostNamesInALine = 10;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly CancellationTokenSource _stopping = new();
    private Task _running = Task.CompletedTask;

    // Of the last round. Only the loop uses them.
    private ImmutableArray<string> _unchecked = [];
    private string? _failure;

    // What was said about each layer that does not fit. The silence of its source changes nothing about that.
    private readonly Dictionary<string, string> _misfits = new(StringComparer.Ordinal);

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
                await Task.Delay(pause, _time, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The server is stopping.
        }
    }

    /// <summary>One round. Returns the time until the next one; null: nothing is left to ask.</summary>
    private async Task<TimeSpan?> TryRoundAsync(CancellationToken ct)
    {
        try
        {
            var pause = await RoundAsync(ct);
            _failure = null;
            return pause;
        }
        catch (Exception error) when (!(error is OperationCanceledException && ct.IsCancellationRequested))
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
        // Beside the compile, so that the wait is not longer than the longer of the two.
        var keysRead = before is null ? WaitForKeysAsync(ct) : Task.CompletedTask;
        var result = await SnapshotCompiler.CompileActiveAsync(
            document,
            FirstRevision,
            sources,
            projection,
            ct,
            // Only of layers that are drawn. The old facts of one that is off would switch it on again.
            known: before?.Layers.ToDictionary(l => l.Key, l => l.Value.Facts, StringComparer.Ordinal),
            ask: before is null ? null : _unchecked.ToHashSet(StringComparer.Ordinal),
            _time
        );

        if (restrict is not null)
        {
            result = result with { Snapshot = restrict(result.Snapshot) };
        }
        if (before is not null)
        {
            Continue(before, result);
        }
        else
        {
            await keysRead;
            if (!Start(result))
            {
                return null;
            }
        }

        _unchecked = result.Unchecked;
        return result.Unchecked.Length > result.Misfits.Length ? retry
            : result.Misfits.Length > 0 ? retry * SlowerForMisfits
            : null;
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
            Warned(ConfigFile.Line(file, warning));
        }
        if (result.Misfits.Length > 0)
        {
            // Nobody has accepted this document before, and the operator is still there to correct it.
            Refuse(result.Errors.Select(e => ConfigFile.Line(file, e)));
            return false;
        }

        var snapshot = result.Snapshot;
        // Before the server is ready: whoever waits for the line that says so has read all of the lines of the load.
        LoadLines(snapshot);
        state.Activate(snapshot);
        var layers = Counted(snapshot.Layers.Count + snapshot.Unavailable.Length, "layer", "layers");
        var off = snapshot.Unavailable.Length == 0 ? "" : $", {snapshot.Unavailable.Length:N0} of them unavailable";
        Loaded(layers + off, snapshot.Revision);
        return true;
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

        if (snapshot.Clients.Count > 0 && snapshot.Server.PublicUrl is not { Scheme: "https" })
        {
            PlainHttp();
        }
    }

    /// <summary>
    /// A later round. It never ends the process, and it activates a snapshot only if something changed: Capabilities are
    /// kept as long as the snapshot is the same object.
    /// </summary>
    private void Continue(Snapshot before, ActiveResult result)
    {
        var after = KeepExtents(before, result.Snapshot);
        if (!ReasonsOf(before).SequenceEqual(ReasonsOf(after)))
        {
            state.Activate(after);
        }

        // Warnings about sources count only the layers of this round, so they are not repeated here.
        ReportMisfits(after, result);
        string[] back = [.. before.Unavailable.Select(l => l.Definition.Name).Where(after.Layers.ContainsKey)];
        if (back.Length > 0)
        {
            Returned(Counted(back.Length, "layer", "layers"), Names(back));
        }

        static IEnumerable<(int, string)> ReasonsOf(Snapshot snapshot) =>
            snapshot.Unavailable.Select(l => (l.Index, l.Reason));
    }

    /// <summary>One line for each error of a layer that did not fail this way before, or one for all if they are many.</summary>
    private void ReportMisfits(Snapshot after, ActiveResult result)
    {
        foreach (var name in _misfits.Keys.Where(after.Layers.ContainsKey).ToList())
        {
            _misfits.Remove(name);
        }

        // The names are complete, the texts end at a limit. A layer without a text is news only if its name is.
        var texts = result.Errors.ToLookup(LayerOf, e => ConfigFile.Line(file, e), StringComparer.Ordinal);
        var news = new List<string>();
        foreach (var name in result.Misfits)
        {
            var text = string.Join('\n', texts[name]);
            var isKnown = _misfits.TryGetValue(name, out var known);
            if (!isKnown || (known != text && known != "" && text != ""))
            {
                news.Add(name);
            }
            if (!isKnown || text != "")
            {
                _misfits[name] = text;
            }
        }

        if (news.Count > MostNamesInALine || news.Any(name => !texts.Contains(name)))
        {
            DoNotFit(Counted(news.Count, "layer does", "layers do"), Names(news));
            return;
        }
        foreach (var line in news.SelectMany(name => texts[name]))
        {
            Warned(line);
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

    private void Refuse(IEnumerable<string> lines)
    {
        var all = lines.ToList();
        foreach (var line in all)
        {
            try
            {
                errorStream.WriteLine(secrets.Clean(KeyMask.Of(line)));
            }
            catch (Exception error)
                when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                Warned(line); // the stream is closed or its disk is full, and the process has to end all the same
            }
        }
        Refused(Counted(all.Count, "error", "errors"));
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

    [LoggerMessage(
        LogLevel.Warning,
        "Configuration: clients are named, but server.public_url is missing or does not start with https:, so access keys travel as plain text. Set public_url to an https address, or put a proxy with TLS in front."
    )]
    private partial void PlainHttp();

    [LoggerMessage(LogLevel.Warning, "Configuration: {Warning}")]
    private partial void Warned(string warning);

    [LoggerMessage(
        LogLevel.Warning,
        "The file of keys gave no result in {Seconds} s. The server starts, and no key is valid until the file can be read."
    )]
    private partial void KeysNotRead(int seconds);

    [LoggerMessage(LogLevel.Warning, "Configuration: {Layers} not fit the database any more: {Names}.")]
    private partial void DoNotFit(string layers, string names);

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

    private static string Counted(int count, string one, string many) => $"{count:N0} {(count == 1 ? one : many)}";
}
