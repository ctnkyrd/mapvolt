using Mapvolt.Config;
using Mapvolt.Core;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>The part of a change that writes, and what is read from the store for it.</summary>
internal sealed partial class ChangeDesk
{
    /// <summary>
    /// Stores, activates and switches, in this order. It has no token on purpose: whoever leaves, the directory and the
    /// server must say the same in the end, or the answer says that they do not. The caller holds the gate of the store.
    /// </summary>
    /// <param name="change">The answer if all goes well, but for the number.</param>
    /// <param name="expected">What <c>active</c> said before the document was checked.</param>
    /// <param name="ready">Belongs to the server after the switch, and to the caller on every other way.</param>
    private ChangeAnswer Finish(
        ChangeAnswer change,
        ActiveRevision expected,
        PreparedConfiguration ready,
        Compiled compiled,
        LiveConfiguration running
    )
    {
        var served = change.ComparedWith;
        RevisionFacts facts;
        try
        {
            var stored = writer.Store(ready.Document, expected, author: null, change.ContentOf).Stored;
            if (stored is null)
            {
                // Somebody else moved 'active' while the tables were asked. If it is as before again, only a new try helps.
                return ReadPointer(running).Fault
                    ?? new(ChangeOutcome.NotStored, served, Reason: "the file 'active' changed meanwhile");
            }
            facts = stored;
        }
        catch (Exception error) // whatever it is, 'active' was not touched
        {
            NotStored(error);
            return new(ChangeOutcome.NotStored, served, Reason: WhyNotWritten(error));
        }

        // Built before the pointer names the revision, so that a defect here changes nothing. It is not an outcome: it goes to
        // the log, and the caller closes the connections.
        var next = factory.Complete(ready, facts, compiled);
        var number = facts.Number;
        var (failure, flushFailed) = Activate(number);
        if (failure is not null)
        {
            // An error does not say on which side of the switch of the pointer it came. Only the pointer does.
            var (now, fault) = ReadPointer(running);
            if (now != new ActiveRevision(number, false))
            {
                if (now == expected)
                {
                    return new(ChangeOutcome.NotActivated, served, number, Reason: failure);
                }
                var known = fault is null or { Outcome: ChangeOutcome.NeedsRestart } ? now?.Number : null;
                if (fault is not null)
                {
                    Volatile.Write(ref _difference, new Difference(served, known));
                }
                return new(ChangeOutcome.TwoWriters, served, number) { ActiveNow = known };
            }
            flushFailed = true;
        }

        try
        {
            all.Switch(next);
        }
        catch (Exception error)
        {
            NotSwitched(error, number);
            Volatile.Write(ref _difference, new Difference(served, number));
            return new(ChangeOutcome.NotSwitched, served, number);
        }
        Volatile.Write(ref _difference, null);
        IsActive(number);
        return change with { Outcome = ChangeOutcome.Active, Revision = number, FlushFailed = flushFailed };
    }

    /// <summary>The reason if there was an error, and whether the disk did not confirm the write.</summary>
    private (string? Failure, bool FlushFailed) Activate(long number)
    {
        try
        {
            var (error, warning) = writer.Activate(number);
            if ((error?.Message ?? warning) is { } said)
            {
                ActivateSaid(null, number, said);
            }
            return (error is null ? null : "the file cannot be written", warning is not null);
        }
        catch (Exception error)
        {
            var reason = WhyNotWritten(error);
            ActivateSaid(error, number, reason);
            return (reason, false);
        }
    }

    /// <summary>Null: the document was compared with what is active.</summary>
    private ChangeAnswer? AgainstBase(long? asked, long? active, LiveConfiguration running)
    {
        if (asked == active)
        {
            return null;
        }
        if (asked is not { } number)
        {
            return new(ChangeOutcome.NoBase, active, active);
        }
        if (active is null)
        {
            return new(ChangeOutcome.BaseWithoutActive);
        }
        try
        {
            var (revision, error) = store.Read(number);
            return error?.Kind == RevisionProblem.NotFound
                ? new(ChangeOutcome.UnknownBase, active, active)
                : new(ChangeOutcome.StaleBase, active, active, SinceBase: SinceBase(revision?.Text, running));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            RevisionNotRead(error, number);
            return new(ChangeOutcome.StaleBase, active, active); // it is another one, whatever it says
        }
    }

    /// <summary>
    /// What has changed since the base. Null: it cannot be told, or not safely. A password in the old document can be hidden
    /// only if it is known, and those of a connection that the server no longer uses are not.
    /// </summary>
    private static string? SinceBase(string? text, LiveConfiguration running)
    {
        if (text is null || ConfigurationDocument.Parse(text).Document is not { } then)
        {
            return null;
        }
        var now = running.Document;
        var known = now
            .Sources.Where(s => running.Connections.ContainsKey(s.Name))
            .Select(s => s.Connection)
            .ToHashSet(StringComparer.Ordinal);
        return then.Sources.All(s => known.Contains(s.Connection))
            ? DocumentComparison.Describe(
                DocumentComparison.Compare(then, now),
                DocumentComparison.UnchangedLayers(then, now)
            )
            : null;
    }

    private (string Text, ChangeAnswer? Refused) ReadStored(long number, long? served)
    {
        try
        {
            var (revision, error) = store.Read(number);
            return revision is not null ? (revision.Text, null)
                : error!.Kind == RevisionProblem.NotFound ? ("", new(ChangeOutcome.NotFound, served, ContentOf: number))
                : ("", new(ChangeOutcome.RevisionUnreadable, served, ContentOf: number, Reason: error.Message));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The file may be whole, so nobody should replace it by one of a backup.
            RevisionNotRead(error, number);
            return ("", new(ChangeOutcome.StoreUnreadable, served, ContentOf: number, Reason: WhyNotRead(error)));
        }
    }

    /// <summary>A stored document with errors: another version wrote it, or somebody put it there by hand.</summary>
    private static ChangeAnswer NotServable(ChangeAnswer invalid, long number) =>
        invalid with
        {
            Outcome = ChangeOutcome.RevisionUnreadable,
            ContentOf = number,
            Reason =
                $"Revision {number} has {DraftWords.Counted(invalid.Errors.Length, "error")}, so this version cannot serve it.",
        };

    /// <summary>
    /// For a <c>rollback</c> while no revision is served: as the start does it, a source that is down only switches its
    /// layers off, so it never stops a repair. There is nothing to compare with.
    /// </summary>
    private async Task<(ChangeAnswer Answer, Compiled? Compiled)> CompileAloneAsync(
        PreparedConfiguration ready,
        CancellationToken limited,
        CancellationToken ct
    )
    {
        try
        {
            var result = await SnapshotCompiler.CompileActiveAsync(
                ready.Document,
                SnapshotLoader.NotStored,
                ready.Sources,
                projection,
                limited
            );
            limited.ThrowIfCancellationRequested(); // a cancelled question may look like a source that is down
            return (
                new(ChangeOutcome.Valid) { Warnings = Warnings(result.Snapshot, result.Warnings) },
                new Compiled(result.Snapshot, result.Unchecked, result.Warnings)
            );
        }
        catch (Exception error)
            when (limited.IsCancellationRequested && error is OperationCanceledException or MapvoltException)
        {
            ct.ThrowIfCancellationRequested();
            return (new(ChangeOutcome.TooSlow), null);
        }
    }

    private static string WhyNotRead(Exception error) =>
        error is UnauthorizedAccessException ? "no permission" : "the disk gave an error";

    /// <summary>In words of our own: the text of an exception has the path of the directory.</summary>
    private static string WhyNotWritten(Exception error) =>
        error switch
        {
            UnauthorizedAccessException => "no permission",
            // ENOSPC of Linux and macOS, and ERROR_DISK_FULL of Windows.
            IOException { HResult: 28 or unchecked((int)0x80070070) } => "the disk is full",
            _ => "the file cannot be written",
        };

    [LoggerMessage(LogLevel.Information, "Revision {Number} is active.")]
    private partial void IsActive(long number);

    [LoggerMessage(LogLevel.Warning, "A revision could not be stored. The active one was not changed.")]
    private partial void NotStored(Exception error);

    [LoggerMessage(LogLevel.Warning, "Making revision {Number} active gave an error: {Reason}")]
    private partial void ActivateSaid(Exception? error, long number, string reason);

    [LoggerMessage(
        LogLevel.Error,
        "Revision {Number} is active in the data directory, but the server could not switch to it. Restart the server."
    )]
    private partial void NotSwitched(Exception error, long number);

    [LoggerMessage(LogLevel.Warning, "Revision {Number} could not be read.")]
    private partial void RevisionNotRead(Exception error, long number);
}
