using System.Collections.Immutable;
using Mapvolt.Config;
using Mapvolt.Core;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>
/// Checks a document against the running server, and is the only one that changes what is active, one at a time. The
/// second of two is refused at once: what it is compared with would be old when its turn comes.
/// </summary>
/// <param name="writer">Stores and activates. The desk does not own it.</param>
/// <param name="gate">Held while a revision is stored and activated, so that no list sees half of it.</param>
internal sealed partial class ChangeDesk(
    RevisionStore store,
    RevisionWriter writer,
    RevisionGate gate,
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

    // One object, because status reads it at any moment and two numbers could be half written.
    private Difference? _difference;

    /// <summary>
    /// What the last command found, if the directory does not name the revision that the server serves. For <c>status</c>
    /// only: every command looks again. <c>Active</c> is null if it is not known, or if no start could serve it: then a
    /// restart would take all layers away.
    /// </summary>
    public (long? Served, long? Active)? NeedsRestart =>
        Volatile.Read(ref _difference) is { } found ? (found.Served, found.Active) : null;

    /// <summary>
    /// What would happen if this document became active. It changes nothing: no file, no active configuration, and the
    /// connections that it opens are closed.
    /// </summary>
    /// <exception cref="OperationCanceledException">The client has left.</exception>
    public Task<ChangeAnswer> PlanAsync(string text, CancellationToken client) =>
        RunAsync(new Order(ChangeKind.Plan, text), client);

    /// <summary>
    /// Stores the document as a new revision, makes it active and serves it. From the moment it is being stored nothing
    /// ends it any more, also not a client that leaves.
    /// </summary>
    /// <param name="baseNumber">The revision that the operator has compared the document with. Null: none.</param>
    /// <exception cref="OperationCanceledException">The client has left. Nothing was stored.</exception>
    public Task<ChangeAnswer> ApplyAsync(string text, long? baseNumber, CancellationToken client) =>
        RunAsync(new Order(ChangeKind.Apply, text, baseNumber), client);

    /// <summary>
    /// As <see cref="ApplyAsync"/>, with the content of a stored revision, which becomes a new one. It is also the repair of
    /// a directory whose active revision is not known or cannot be read.
    /// </summary>
    /// <exception cref="OperationCanceledException">The client has left. Nothing was stored.</exception>
    public Task<ChangeAnswer> RollbackAsync(long number, CancellationToken client) =>
        RunAsync(new Order(ChangeKind.Rollback, "", number), client);

    private async Task<ChangeAnswer> RunAsync(Order order, CancellationToken client)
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
            return Clean(await ChangeAsync(order, texts, work.Token), texts);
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
    /// for, but a revision that is being stored is.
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
    private async Task<ChangeAnswer> ChangeAsync(
        Order order,
        List<(string Source, string Connection)> texts,
        CancellationToken ct
    )
    {
        var running = all.Active;
        var served = Served(running);
        if (running.State.Current is null && !running.State.IsUnreadable)
        {
            return new(ChangeOutcome.Starting);
        }
        var (pointer, fault) = ReadPointer(running);
        var isRollback = order.Kind == ChangeKind.Rollback;
        var isRepair = isRollback && fault?.Outcome is ChangeOutcome.PointerDamaged or ChangeOutcome.ActiveUnreadable;
        if (fault is not null && !isRepair)
        {
            return fault;
        }
        // Before the document is read: with another base its errors are not what matters.
        var (text, refused) = order.Kind switch
        {
            ChangeKind.Apply => (order.Text, AgainstBase(order.Number, pointer?.Number, running)),
            ChangeKind.Rollback => ReadStored(order.Number!.Value, served),
            _ => (order.Text, null),
        };
        if (refused is not null)
        {
            return refused;
        }
        var parsed = ConfigurationDocument.Parse(text);
        if (parsed.Document is not { } document)
        {
            var invalid = Invalid(parsed.Errors, served);
            return isRollback ? NotServable(invalid, order.Number!.Value) : invalid;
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
            return new(ChangeOutcome.TooSlow, served);
        }
        var mayHaveRead = false;
        try
        {
            texts.AddRange(ready.Connections.Select(c => (c.Key, c.Value)));
            var held = StoredPasswords.In(text, texts);
            // What is stored already is not refused: that would stop a repair, and the password stays where it is.
            if (!isRollback && held is [var (line, source), ..])
            {
                return new(ChangeOutcome.HoldsPassword, served) { Errors = [new(line, 0, "")], Sources = [source] };
            }
            var contentOf = isRollback ? order.Number : null;
            // Not for a repair: the document is served, but the directory does not say so.
            if (
                order.Kind != ChangeKind.Plan
                && !isRepair
                && served is not null
                && document.Digest == running.Document.Digest
            )
            {
                return new(ChangeOutcome.Same, served, served, ContentOf: contentOf)
                {
                    NewConnections = Moved(ready, running),
                };
            }

            try
            {
                await Task.WhenAll(all.UntilSettledAsync(limited.Token), _ending.WaitAsync(limited.Token));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new(ChangeOutcome.NotSettled, served);
            }
            mayHaveRead = true;
            var (answer, compiled) =
                isRollback && served is null
                    ? await CompileAloneAsync(ready, limited.Token, ct)
                    : await CompileAsync(ready, running, limited.Token, ct);
            if (compiled is null || order.Kind == ChangeKind.Plan)
            {
                return answer;
            }

            try
            {
                await gate.WaitAsync(limited.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new(ChangeOutcome.TooSlow, served);
            }
            try
            {
                // A second look: the wait can end with the gate although the client left, or the server began to stop, at
                // the same moment. No test can hit it. It is the last way out: after it nothing looks at a token.
                ct.ThrowIfCancellationRequested();
                var change = answer with
                {
                    Replaced = isRepair ? null : pointer?.Number, // nobody can go back to what cannot be read
                    ContentOf = contentOf,
                    LayersOff = compiled.Snapshot.Unavailable.Length,
                    NewConnections = [], // they are in use then
                    HeldPasswords = isRollback
                        ? [.. held.Take(HeldPassword.Most).Select(h => new HeldPassword(h.Line, h.Source))]
                        : [],
                };
                return Finish(change, pointer!.Value, ready, compiled, running);
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            // Asked of the server itself, and not remembered: whatever failed on the way, what is served is never closed.
            if (!ReferenceEquals(all.Active.State, ready.State))
            {
                if (mayHaveRead) // else the reads of an earlier document still count
                {
                    _ending = ready.EndedAsync();
                }
                await ready.DisposeAsync();
            }
        }
    }

    /// <summary>Without <see cref="Compiled"/> the answer is a refusal.</summary>
    /// <param name="limited">Ends with <paramref name="ct"/>, or when the time is over.</param>
    private async Task<(ChangeAnswer Answer, Compiled? Compiled)> CompileAsync(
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
            return (new(ChangeOutcome.TooSlow, served), null);
        }
        catch (MapvoltException error) when (error.Kind is ErrorKind.SourceUnavailable or ErrorKind.Busy)
        {
            NoAnswer(error); // the text for the client sends the operator to the log
            return (
                new(ChangeOutcome.Invalid, served, Reason: error.Message) { Sources = [.. ready.State.DownSources] },
                null
            );
        }
        if (result.Snapshot is not { } after)
        {
            var invalid = Invalid(result.Errors, served);
            return (invalid with { Errors = Once(invalid.Errors, [.. ready.Unusable]) }, null);
        }

        var moved = Moved(ready, running);
        // What is known about its tables may belong to another database.
        if (result.SilentSources.Intersect(moved).ToImmutableArray() is { Length: > 0 } unknown)
        {
            return (new(ChangeOutcome.Invalid, served) { Sources = unknown }, null);
        }

        var isSame = served is not null && document.Digest == old.Digest;
        var lost = served is null ? [] : ClientLosses.Between(before, after);
        var answer = new ChangeAnswer(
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
            Warnings = Warnings(after, result.Warnings),
            Sources = result.SilentSources,
            NewConnections = isSame ? moved : [],
        };
        return (answer, new Compiled(after, result.Unchecked, result.Warnings));
    }

    /// <summary>
    /// Every layer of a source without a usable connection ends with the same long text. Only the first one keeps it: the
    /// others still have their line of the document.
    /// </summary>
    private static ImmutableArray<ErrorLine> Once(ImmutableArray<ErrorLine> errors, string[] unusable)
    {
        var said = new HashSet<string>(StringComparer.Ordinal);
        return
        [
            .. errors.Select(error =>
                unusable.FirstOrDefault(why => error.Message.EndsWith($" {why}", StringComparison.Ordinal)) is { } why
                && !said.Add(why)
                    ? error with
                    {
                        Message = error.Message[..^(why.Length + 1)],
                    }
                    : error
            ),
        ];
    }

    private static ImmutableArray<ErrorLine> Warnings(Snapshot after, ImmutableArray<ConfigurationError> compiled)
    {
        var withoutPlace = new InspectionReport().Lines(after, _ => true, compiled);
        if (SnapshotLoader.PlainHttpWarning(after) is { } http)
        {
            withoutPlace = withoutPlace.Prepend(http); // the order of the log
        }
        return [.. compiled.Select(ErrorLine.Of), .. withoutPlace.Select(message => new ErrorLine(0, 0, message))];
    }

    /// <summary>The sources of both documents whose connection has another text than the one that the server uses.</summary>
    private static ImmutableArray<string> Moved(PreparedConfiguration ready, LiveConfiguration running) =>
        [
            .. ready
                .Document.Sources.Select(s => s.Name)
                .Where(name =>
                    running.Document.Sources.Any(s => s.Name == name)
                    && running.Connections.GetValueOrDefault(name) != ready.Connections.GetValueOrDefault(name)
                ),
        ];

    /// <summary>
    /// What <c>active</c> names, null if it cannot be asked, and what is wrong with it for a command. It also tells
    /// <see cref="NeedsRestart"/>.
    /// </summary>
    private (ActiveRevision? Active, ChangeAnswer? Fault) ReadPointer(LiveConfiguration running)
    {
        var fault = FaultOfPointer(running, out var active);
        var found = fault switch
        {
            null => null,
            { Outcome: ChangeOutcome.NeedsRestart } => new Difference(fault.ComparedWith, fault.Revision),
            // The start found it too, and the status has its reason already.
            _ when running.State.IsUnreadable => null,
            _ => new Difference(fault.ComparedWith, null), // a restart would take all layers away
        };
        Volatile.Write(ref _difference, found);
        return (active, fault);
    }

    /// <summary>
    /// Null: the directory says what the server serves. Else a comparison would be with something that is not active, or
    /// that nobody can go back to.
    /// </summary>
    private ChangeAnswer? FaultOfPointer(LiveConfiguration running, out ActiveRevision? read)
    {
        var (served, isUnreadable) = (Served(running), running.State.IsUnreadable);
        read = null;
        long? number = null;
        try
        {
            if (store.ActiveIsFolder())
            {
                return new(ChangeOutcome.PointerIsFolder, served);
            }
            var active = store.ReadActive();
            read = active;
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
            return new(ChangeOutcome.StoreUnreadable, served, number, Reason: WhyNotRead(error));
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

    [LoggerMessage(LogLevel.Warning, "The active revision could not be read.")]
    private partial void StoreNotRead(Exception error);

    private enum ChangeKind
    {
        Plan,
        Apply,
        Rollback,
    }

    /// <param name="Text">Empty for a <c>rollback</c>: its document is read from the store.</param>
    /// <param name="Number">The base of an <c>apply</c>, or the revision that a <c>rollback</c> goes back to.</param>
    private sealed record Order(ChangeKind Kind, string Text, long? Number = null);

    private sealed record Difference(long? Served, long? Active);
}
