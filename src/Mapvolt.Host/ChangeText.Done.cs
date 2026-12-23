using System.Text;
using System.Text.Json;
using Mapvolt.Config;

namespace Mapvolt.Host;

/// <summary>The texts of <c>apply</c> and <c>rollback</c>.</summary>
internal static partial class ChangeText
{
    // As many as the server names, so with this number there may be more.
    private const int MostHeldPasswords = 100;

    /// <param name="file">The document of <c>apply</c> as the command line named it. Null: standard input.</param>
    /// <param name="asked">The number on the command line: <c>--base</c> of apply, the revision of rollback.</param>
    /// <returns>As <see cref="Plan"/>. Null: an outcome that a change does not have.</returns>
    public static (int Code, string Text)? Change(
        JsonElement root,
        bool isRollback,
        string? file,
        long? asked,
        ProgramName program
    )
    {
        if (!Outcomes.TryGetValue(AdminText.Text(root, "outcome"), out var outcome))
        {
            return null;
        }
        var shown = file is null ? null : Draft.Visible(file);
        return outcome switch
        {
            ChangeOutcome.Active => (0, Active(root, isRollback, shown, program)),
            ChangeOutcome.Same => (0, Unneeded(root, isRollback, asked, program)),
            _ => Refused(root, outcome, isRollback, shown, asked, program) is { } why ? (1, why) : null,
        };
    }

    private static string Active(JsonElement root, bool isRollback, string? file, ProgramName program)
    {
        var number = root.GetProperty("revision").GetInt64();
        var content = isRollback ? root.GetProperty("content_of").GetInt64() : 0;
        var replaced = Number(root, "replaced");
        var isAlone = isRollback && Number(root, "compared_with") is null; // nothing was served, so nothing compared
        var text = new StringBuilder();
        if (!isAlone)
        {
            text.Append(Block(root, "changes")).Append("\n\n");
            if (AdminText.Maybe(root, "losses") is not null)
            {
                text.Append(Block(root, "losses")).Append("\n\n");
            }
        }
        var warnings = Lines(root, "warnings", isRollback ? $"revision {content}" : file);
        var counted = "";
        if (warnings.Length > 0)
        {
            text.Append("Warnings:\n").AppendJoin('\n', warnings).Append('\n');
            counted = $", with {DraftWords.Counted(warnings.Length, "warning")},";
        }

        text.Append($"Revision {number} is active{counted} and maps are served from it.");
        if (isRollback)
        {
            text.Append($" It has the content of revision {content}");
            text.Append(
                isAlone ? ". The server served no revision, so nothing could be compared."
                : replaced is null ? "."
                : $" and replaces revision {replaced}."
            );
        }
        else if (replaced is null)
        {
            text.Append(" It is the first one, so there is no earlier one to go back to.");
        }
        text.Append('\n');

        var off = root.GetProperty("layers_off").GetInt32();
        if (off > 0)
        {
            text.Append($"{DraftWords.Counted(off, "layer")} cannot be drawn now. See {program.Of("status")}.\n");
        }
        if (root.GetProperty("flush_failed").GetBoolean())
        {
            text.Append(
                "The disk did not confirm the write: after a power cut the old revision may be live again. Check free space and disk errors.\n"
            );
        }
        if (!isAlone && replaced is not null)
        {
            text.Append($"To undo: {program.Of($"rollback {replaced}")}\n");
        }
        if (isRollback)
        {
            NotTakenBack(text, root, number, content, program);
        }
        return text.ToString();
    }

    /// <summary>What a rollback leaves as it is, and the passwords that the old content holds.</summary>
    private static void NotTakenBack(
        StringBuilder text,
        JsonElement root,
        long number,
        long content,
        ProgramName program
    )
    {
        text.Append("Not taken back: the data in your tables, their columns, and passwords.\n");
        text.Append("Your own document may still hold what you just took back. Get this revision into a new file:\n");
        text.Append($"  {program.Of($"show {number}")} > mapvolt-{number}.yaml\n");
        var lines = root.GetProperty("held_passwords");
        foreach (var held in lines.EnumerateArray())
        {
            text.Append(
                $"Line {held.GetProperty("line").GetInt32()} of revision {content} holds the password of source {AdminText.Text(held, "source")}. Change that password in the database: stored revisions are never deleted.\n"
            );
        }
        if (lines.GetArrayLength() == MostHeldPasswords)
        {
            text.Append($"Only the first {MostHeldPasswords} lines are named.\n");
        }
    }

    /// <summary>What is asked for is active already.</summary>
    private static string Unneeded(JsonElement root, bool isRollback, long? asked, ProgramName program)
    {
        var active = root.GetProperty("revision").GetInt64();
        var text = new StringBuilder(
            !isRollback
                ? $"Nothing to apply: the active revision {active} says the same. Nothing was changed, and a changed comment is not stored either.\n"
            : active == asked ? $"Nothing to do: revision {active} is already active.\n"
            : $"Nothing to do: revision {active} is active and has the same content as revision {asked}. No revision was stored.\n"
        );
        foreach (var source in Names(root, "new_connections"))
        {
            text.Append(
                $"The file with the connection of source {source} has changed. The server still uses the old connection. Run {program.Of("plan")} first: it says whether the new connection works. Then restart the server to use it.\n"
            );
        }
        return text.ToString();
    }

    private static string? Refused(
        JsonElement root,
        ChangeOutcome outcome,
        bool isRollback,
        string? file,
        long? asked,
        ProgramName program
    )
    {
        var not = isRollback ? "Not rolled back:" : "Not applied:";
        var served = Number(root, "compared_with");
        // What the maps show now, and whether a restart would keep it.
        var still = served is null
            ? "\nThe server serves no layers."
            : $"\nMaps are still served from revision {served}.";
        var keep = served is null ? still : $"{still} Do not restart the server before this is fixed.";
        var (plan, history) = (program.Of("plan"), program.Of("history"));
        long Revision() => root.GetProperty("revision").GetInt64();
        switch (outcome)
        {
            case ChangeOutcome.Invalid:
                return isRollback ? NoLongerFits(root, not, asked, program)
                    : Lines(root, "errors", file) is { Length: > 0 } errors
                        ? $"{Listed(not, errors)}\nCorrect the document, then run {plan}."
                    : Unchecked(root, not);
            case ChangeOutcome.HoldsPassword:
                return HoldsPassword(root, not);
            case ChangeOutcome.NoBase:
                return $"{not} revision {Revision()} is active, so apply needs --base. Run {plan} to see what your document changes: it prints the command. {Unchanged}";
            case ChangeOutcome.StaleBase:
                var moved =
                    $"{not} your plan compared with revision {asked}, but revision {Revision()} is active now. {Unchanged}\n";
                return AdminText.Maybe(root, "since_base") is null
                    ? $"{moved}Run {plan} again, then apply."
                    : $"{moved}Changed since revision {asked}:\n{Block(root, "since_base")}\nIf your document does not hold these changes, applying it undoes them. Run {plan} again, then apply.";
            case ChangeOutcome.UnknownBase:
                return $"{not} there is no revision {asked}. Revision {Revision()} is active. Run {plan} again. {Unchanged}";
            case ChangeOutcome.BaseWithoutActive:
                return $"{not} --base {asked} was given, but no revision is active. Run {plan} again. {Unchanged}";
            case ChangeOutcome.NotFound:
                return $"{not} there is no revision {asked}. List them with {history}. {Unchanged}";
            case ChangeOutcome.RevisionUnreadable:
                var reason = Sentence(AdminText.Text(root, "reason"));
                var faults = Lines(root, "errors", $"revision {asked}");
                return faults.Length == 0
                    ? $"{not} revision {asked} cannot be read: {reason} Choose another one ({history}), or restore the file from a backup. {Unchanged}"
                    : $"{not} {reason}\n{string.Join('\n', faults)}\nChoose another revision: {history}. {Unchanged}";
            case ChangeOutcome.NotStored:
                return $"{not} the revision could not be stored: {AdminText.Text(root, "reason")}. Check free space and the permissions of the data directory, then run the command again. The active revision was not changed.{still}";
            case ChangeOutcome.NotActivated:
                return $"Not activated: revision {Revision()} is stored, but could not be made active: {AdminText.Text(root, "reason")}. Check free space and the permissions of the data directory, then run the command again. The active revision was not changed.{still}";
            case ChangeOutcome.TwoWriters:
                return Number(root, "active_now") is { } now
                    ? $"Check now: revision {now} is active, not your new revision {Revision()}. Something else writes to this data directory, for example a second server: stop it, then restart this server.{still}"
                    : $"Check now: it is not known which revision is active. Do not restart the server yet. Check the permissions and the disk of the data directory, then run {history}.{still}";
            case ChangeOutcome.ActiveMoved:
                return $"{not} the file 'active' changed while this command was running: something else writes to this data directory. This command changed nothing. Stop the other writer, then run the command again.{still}";
            case ChangeOutcome.NotSwitched:
                var number = Revision();
                var running = served is null ? "no layers" : $"revision {served}";
                var back = served is null ? "" : $"\nTo go back after the restart: {program.Of($"rollback {served}")}";
                return $"Revision {number} is active in the data directory, but the running server still serves {running}. Restart the server: it then serves revision {number}, and you need not repeat the command.{back}";
            default:
                var after = outcome switch
                {
                    ChangeOutcome.PointerDamaged or ChangeOutcome.PointerIsFolder => keep,
                    ChangeOutcome.ActiveUnreadable => still,
                    ChangeOutcome.StoreUnreadable => Number(root, "content_of") is null ? keep : still,
                    _ => "",
                };
                return Refusal(root, outcome, program) is { } why ? $"{not} {why} {Unchanged}{after}" : null;
        }
    }

    /// <summary>A rollback whose document is not valid, or whose sources cannot be asked.</summary>
    /// <param name="content">The revision that was asked for. The answer for this does not repeat it.</param>
    private static string NoLongerFits(JsonElement root, string not, long? content, ProgramName program)
    {
        var errors = Lines(root, "errors", $"revision {content}");
        if (errors.Length > 0)
        {
            return $"{not} revision {content} no longer fits your database:\n{string.Join('\n', errors)}\nRevision {Number(root, "compared_with")} is still active and maps are served from it. Change the database, or get the document with {program.Of($"show {content}")} > old.yaml, edit it and apply it.";
        }
        var sources = Names(root, "sources");
        if (AdminText.Maybe(root, "reason") is not null || sources.Length == 0)
        {
            return Unchecked(root, not);
        }
        // Silent, and with another connection than the server uses.
        return sources.Length == 1
            ? $"{not} {Named(sources)} of revision {content} uses another connection than the server uses now, and that database does not answer. What is known about its tables may belong to another database. Try again when it answers. If you changed the file of the connection, you can also put the old connection back. {Unchanged}"
            : $"{not} {Named(sources)} of revision {content} use other connections than the server uses now, and those databases do not answer. What is known about their tables may belong to another database. Try again when they answer. If you changed the files of the connections, you can also put the old connections back. {Unchanged}";
    }
}
