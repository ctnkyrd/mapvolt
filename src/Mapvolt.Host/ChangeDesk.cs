using System.Collections.Immutable;
using Mapvolt.Config;
using Mapvolt.Core;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>
/// Checks a document against the running server, one at a time. The second of two is refused at once: what it is compared
/// with would be old when its turn comes.
/// </summary>
/// <param name="writer">Stores and activates. The desk does not own it.</param>
/// <param name="gate">Held while a revision is stored and activated, so that no list sees half of it.</param>
#pragma warning disable CS9113 // Checking a document needs neither of the two. A change does.
internal sealed partial class ChangeDesk(
    RevisionStore store,
    RevisionWriter writer,
    RevisionGate gate,
#pragma warning restore CS9113
    LiveConfigurations all,
    ConfigurationFactory factory,
    IProjection projection,
    ILogger<ChangeDesk> logger,
    TimeProvider? time = null
) : IAsyncDisposable
{
    /// <summary>For the preparation of the sources, the wait before the compile and the compile together.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(120);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();

    // The end of the last reads for a document that was not kept: a silent database holds them after their compile. The
    // next compile waits for it, so that there are never the connections of three. Only who holds the gate uses it.
    private Task _ending = Task.CompletedTask;

    /// <summary>
    /// What would happen if this document became active. It changes nothing: no file, no active configuration, and the
    /// connections that it opens are closed.
    /// </summary>
    /// <exception cref="OperationCanceledException">The client has left.</exception>
    public async Task<ChangeAnswer> PlanAsync(string text, CancellationToken client)
    {
        if (!_gate.Wait(0, CancellationToken.None))
        {
            return new(_stopping.IsCancellationRequested ? ChangeOutcome.Stopping : ChangeOutcome.Running);
        }
        try
        {
            using var work = CancellationTokenSource.CreateLinkedTokenSource(client, _stopping.Token);
            work.Token.ThrowIfCancellationRequested();
            var texts = all.Active.Connections.Select(c => (c.Key, c.Value)).ToList();
            return Clean(await CheckAsync(text, texts, work.Token), texts);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested && !client.IsCancellationRequested)
        {
            return new(ChangeOutcome.Stopping);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Ends a compile, and every later call is refused. Its client still gets an answer. A silent database is not waited
    /// for.
    /// </summary>
    public async Task StopAsync()
    {
        await _stopping.CancelAsync();
        await _gate.WaitAsync();
        _gate.Release();
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    /// <summary>
    /// The only exit of a text. Keys go first: a password that is the start of a key would leave the rest of the key.
    /// </summary>
    private static ChangeAnswer Clean(ChangeAnswer answer, List<(string Source, string Connection)> texts)
    {
        return answer with
        {
            Changes = Maybe(answer.Changes),
            Losses = Maybe(answer.Losses),
            SinceBase = Maybe(answer.SinceBase),
            Reason = Maybe(answer.Reason),
            Errors = [.. answer.Errors.Select(e => e with { Message = Hide(e.Message) })],
            Warnings = [.. answer.Warnings.Select(w => w with { Message = Hide(w.Message) })],
        };

        string? Maybe(string? text) => text is null ? null : Hide(text);
        string Hide(string text) => StoredPasswords.Hide(KeyMask.Of(text), texts);
    }

    /// <param name="texts">The connections of the running configuration. Those of the document are added.</param>
    private async Task<ChangeAnswer> CheckAsync(
        string text,
        List<(string Source, string Connection)> texts,
        CancellationToken ct
    )
    {
        var running = all.Active;
        if (running.State.Current is null && !running.State.IsUnreadable)
        {
            return new(ChangeOutcome.Starting);
        }
        if (ReadPointer(running) is { } refused)
        {
            return refused;
        }
        var parsed = ConfigurationDocument.Parse(text);
        if (parsed.Document is not { } document)
        {
            return Invalid(parsed.Errors, Served(running));
        }

        using var limit = new CancellationTokenSource(Limit, time ?? TimeProvider.System);
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        PreparedConfiguration ready;
        try
        {
            ready = factory.PrepareUntil(document, limited.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(ChangeOutcome.TooSlow, Served(running));
        }
        var mayHaveRead = false;
        try
        {
            texts.AddRange(ready.Connections.Select(c => (c.Key, c.Value)));
            if (StoredPasswords.In(text, texts) is [var (line, source), ..])
            {
                return new(ChangeOutcome.HoldsPassword, Served(running))
                {
                    Errors = [new(line, 0, "")],
                    Sources = [source],
                };
            }

            try
            {
                await Task.WhenAll(all.UntilSettledAsync(limited.Token), _ending.WaitAsync(limited.Token));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new(ChangeOutcome.NotSettled, Served(running));
            }
            mayHaveRead = true;
            return await CompileAsync(ready, running, limited.Token, ct);
        }
        finally
        {
            if (mayHaveRead) // else the reads of an earlier document still count
            {
                _ending = ready.EndedAsync();
            }
            await ready.DisposeAsync();
        }
    }

    /// <param name="limited">Ends with <paramref name="ct"/>, or when the time is over.</param>
    private async Task<ChangeAnswer> CompileAsync(
        PreparedConfiguration ready,
        LiveConfiguration running,
        CancellationToken limited,
        CancellationToken ct
    )
    {
        var (old, document) = (running.Document, ready.Document);
        var (before, served) = (running.State.Current!, Served(running));
        CompileResult result;
        try
        {
            result = await SnapshotCompiler.CompileAsync(
                document,
                SnapshotLoader.NotStored,
                ready.Sources,
                projection,
                limited,
                served is null ? null : new RunningConfiguration(old, before)
            );
        }
        catch (Exception error)
            when (limited.IsCancellationRequested && error is OperationCanceledException or MapvoltException)
        {
            // A driver may report a cancel as an error of the connection.
            ct.ThrowIfCancellationRequested();
            return new(ChangeOutcome.TooSlow, served);
        }
        catch (MapvoltException error) when (error.Kind is ErrorKind.SourceUnavailable or ErrorKind.Busy)
        {
            NoAnswer(error); // the text for the client sends the operator to the log
            return new(ChangeOutcome.Invalid, served, Reason: error.Message) { Sources = [.. ready.State.DownSources] };
        }
        if (result.Snapshot is not { } after)
        {
            return Invalid(result.Errors, served);
        }

        ImmutableArray<string> moved =
        [
            .. document
                .Sources.Select(s => s.Name)
                .Where(name =>
                    old.Sources.Any(s => s.Name == name)
                    && running.Connections.GetValueOrDefault(name) != ready.Connections.GetValueOrDefault(name)
                ),
        ];
        // What is known about its tables may belong to another database.
        if (result.SilentSources.Intersect(moved).ToImmutableArray() is { Length: > 0 } unknown)
        {
            return new(ChangeOutcome.Invalid, served) { Sources = unknown };
        }

        var isSame = served is not null && document.Digest == old.Digest;
        var withoutPlace = new InspectionReport().Lines(after, _ => true, result.Warnings);
        if (SnapshotLoader.PlainHttpWarning(after) is { } http)
        {
            withoutPlace = withoutPlace.Prepend(http); // the order of the log
        }
        var lost = served is null ? [] : ClientLosses.Between(before, after);
        return new(
            isSame ? ChangeOutcome.Same : ChangeOutcome.Valid,
            served,
            Changes: DocumentComparison.Describe(
                DocumentComparison.Compare(old, document),
                DocumentComparison.UnchangedLayers(old, document)
            ),
            // With the same document, clients are mentioned only if a changed table takes something from them.
            Losses: served is null || (isSame && lost.IsEmpty) ? null : ClientLosses.Describe(lost)
        )
        {
            Warnings =
            [
                .. result.Warnings.Select(ErrorLine.Of),
                .. withoutPlace.Select(message => new ErrorLine(0, 0, message)),
            ],
            Sources = result.SilentSources,
            NewConnections = isSame ? moved : [],
        };
    }

    /// <summary>
    /// Null: the directory says what the server serves. Else a comparison would be with something that is not active, or
    /// that nobody can go back to.
    /// </summary>
    private ChangeAnswer? ReadPointer(LiveConfiguration running)
    {
        var (served, isUnreadable) = (Served(running), running.State.IsUnreadable);
        long? number = null;
        try
        {
            if (store.ActiveIsFolder())
            {
                return new(ChangeOutcome.PointerIsFolder, served);
            }
            var active = store.ReadActive();
            number = active.Number;
            // With one revision, the store takes a pointer that is gone for a new directory. Here one was active, and a
            // restart would take all layers away.
            if (active.IsDamaged || (number is null && (served is not null || isUnreadable)))
            {
                return new(ChangeOutcome.PointerDamaged, served);
            }
            if (number is { } known && WhyUnreadable(known, served) is { } reason)
            {
                return new(ChangeOutcome.ActiveUnreadable, served, number, Reason: reason);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Not the content is at fault, so another revision would not help.
            StoreNotRead(error);
            var reason = error is UnauthorizedAccessException ? "no permission" : "the disk gave an error";
            return new(ChangeOutcome.StoreUnreadable, served, number, Reason: reason);
        }
        return number == served && !isUnreadable ? null : new(ChangeOutcome.NeedsRestart, served, number);
    }

    /// <summary>
    /// Why no start could serve the active revision. Null: it could. The document of the one that is served has no errors, so
    /// only another one is parsed.
    /// </summary>
    private string? WhyUnreadable(long number, long? served)
    {
        var (revision, error) = store.Read(number);
        if (revision is null || number == served)
        {
            return error?.Message;
        }
        var errors = ConfigurationDocument.Parse(revision.Text).Errors.Length;
        if (errors == 0)
        {
            return null;
        }
        var cannot = $"Revision {number} has {DraftWords.Counted(errors, "error")}, so this version cannot serve it.";
        // Without a served revision there are no layers that a restart could take away.
        return served is null ? cannot : $"{cannot} Do not restart the server: it would then serve no layers.";
    }

    /// <summary>Null: no revision is served.</summary>
    private static long? Served(LiveConfiguration running) =>
        running.State.Current is { Revision: > SnapshotLoader.NotStored and var number } ? number : null;

    private static ChangeAnswer Invalid(ImmutableArray<ConfigurationError> errors, long? served) =>
        new(ChangeOutcome.Invalid, served) { Errors = [.. errors.Select(ErrorLine.Of)] };

    [LoggerMessage(LogLevel.Warning, "A document could not be checked, because a source gave no answer.")]
    private partial void NoAnswer(Exception error);

    [LoggerMessage(LogLevel.Warning, "The active revision could not be read, so a command was refused.")]
    private partial void StoreNotRead(Exception error);
}
