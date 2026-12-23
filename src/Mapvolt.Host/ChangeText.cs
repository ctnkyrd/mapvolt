using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using Mapvolt.Config;

namespace Mapvolt.Host;

/// <summary>
/// What a command that checks or changes the configuration prints for a <see cref="ChangeAnswer"/>. The outcome is read
/// first. An answer of another form throws, and every text of the server is made safe for a terminal.
/// </summary>
internal static partial class ChangeText
{
    private const string Unchanged = "Nothing was changed.";

    private static readonly FrozenDictionary<string, ChangeOutcome> Outcomes = Enum.GetValues<ChangeOutcome>()
        .ToFrozenDictionary(o => JsonNamingPolicy.SnakeCaseLower.ConvertName($"{o}"), StringComparer.Ordinal);

    /// <param name="file">The document as the command line named it. Null: standard input.</param>
    /// <returns>
    /// The exit code and the text. With 1 the text is a refusal, without its <c>mapvolt:</c>. Null: an outcome that
    /// <c>plan</c> does not know.
    /// </returns>
    public static (int Code, string Text)? Plan(JsonElement root, string? file, ProgramName program)
    {
        const string Not = "Not compared:";
        if (!Outcomes.TryGetValue(AdminText.Text(root, "outcome"), out var outcome))
        {
            return null;
        }
        var shown = file is null ? null : Draft.Visible(file);
        return outcome switch
        {
            ChangeOutcome.Valid => Valid(root, shown, program),
            ChangeOutcome.Same => (0, Same(root, shown)),
            ChangeOutcome.Invalid => (
                1,
                Lines(root, "errors", shown) is { Length: > 0 } errors
                    ? Listed("Not valid:", errors)
                    : Unchecked(root, Not)
            ),
            ChangeOutcome.HoldsPassword => (1, HoldsPassword(root, "Not valid:")),
            _ => Refusal(root, outcome, program) is { } why ? (1, $"{Not} {why} {Unchanged}") : null,
        };
    }

    private static (int Code, string Text) Valid(JsonElement root, string? file, ProgramName program)
    {
        var with = Number(root, "compared_with");
        var text = new StringBuilder(
            with is null
                ? "Compared with no revision: none is active yet.\n\n"
                : $"Compared with revision {with} (active).\n\n"
        );
        text.Append(Block(root, "changes")).Append("\n\n");
        if (AdminText.Maybe(root, "losses") is not null)
        {
            text.Append(Block(root, "losses")).Append("\n\n");
        }
        var warnings = Lines(root, "warnings", file);
        Verdict(text, warnings, "Nothing has changed yet.");
        text.Append(Checked(root));
        if (file is null)
        {
            var andBase = with is null ? "" : $", and add --base {with}";
            text.Append($"To activate, run the same command with apply in place of plan{andBase}.\n");
        }
        else
        {
            var apply = $"apply {ProgramName.Quoted(file)}{(with is null ? "" : $" --base {with}")}";
            text.Append($"To activate: {program.Of(apply)}\n");
        }
        return (warnings.Length == 0 ? 0 : 2, text.ToString());
    }

    /// <summary>The document says what the active one says. Warnings do not change the exit code: nothing waits.</summary>
    private static string Same(JsonElement root, string? file)
    {
        var text = new StringBuilder(Block(root, "changes")).Append('\n');
        // The server sends losses here only if a table changed under the same document.
        if (AdminText.Maybe(root, "losses") is not null)
        {
            text.Append($"\nThe document is the same, but the tables have changed.\n{Block(root, "losses")}\n\n");
        }
        Verdict(text, Lines(root, "warnings", file), "Nothing to apply.");
        foreach (var source in Names(root, "new_connections"))
        {
            text.Append(
                $"The file with the connection of source {source} has changed. The server still uses the old connection. The new one was checked: restart the server to use it.\n"
            );
        }
        return text.Append(Checked(root)).ToString();
    }

    private static string Listed(string start, string[] errors) =>
        $"{start} {DraftWords.Counted(errors.Length, "error")}. {Unchanged}\n{string.Join('\n', errors)}";

    /// <summary>An answer without errors in the document: why a source could not be checked.</summary>
    private static string Unchecked(JsonElement root, string not)
    {
        var sources = Names(root, "sources");
        if (AdminText.Maybe(root, "reason") is not null)
        {
            var which = sources.Length == 0 ? "" : $"{Named(sources)} cannot be checked. ";
            return $"{not} {which}{Sentence(AdminText.Text(root, "reason"))} {Unchanged}";
        }
        // Silent, and with another connection than the server uses.
        return sources switch
        {
            [_] =>
                $"{not} the connection of {Named(sources)} has changed, and its database does not answer. What is known about its tables may belong to another database. Try again when it answers, or put the old connection back. {Unchanged}",
            [_, ..] =>
                $"{not} the connections of {Named(sources)} have changed, and their databases do not answer. What is known about their tables may belong to another database. Try again when they answer, or put the old connections back. {Unchanged}",
            _ => throw new JsonException(), // never "0 errors"
        };
    }

    private static string HoldsPassword(JsonElement root, string start)
    {
        var errors = root.GetProperty("errors");
        var sources = Names(root, "sources");
        if (errors.GetArrayLength() == 0 || sources.Length == 0)
        {
            throw new JsonException();
        }
        return $"{start} line {errors[0].GetProperty("line").GetInt32()} of the document holds the password of {Named(sources)}. Stored revisions are never deleted, so this document is not stored. Take the password out of that line. If the word stands there for another reason, the password is too easy to guess: change it in the database. {Unchanged}";
    }

    /// <summary>A refusal that says nothing about the document. Null: none of these.</summary>
    private static string? Refusal(JsonElement root, ChangeOutcome outcome, ProgramName program)
    {
        var (history, rollback) = (program.Of("history"), program.Of("rollback N"));
        return outcome switch
        {
            ChangeOutcome.Running => "another plan, apply or rollback is running. Try again when it has ended.",
            ChangeOutcome.Starting => "the server is still starting. Try again in a moment.",
            ChangeOutcome.Stopping => "the server is stopping. Run the command again when it has started.",
            ChangeOutcome.NotSettled =>
                "the server is still finishing work of an earlier revision or command. Try again in a few minutes.",
            ChangeOutcome.TooSlow =>
                "checking the document took longer than 2 minutes, a fixed limit. Try again when the database is less busy.",
            ChangeOutcome.PointerDamaged =>
                $"the file 'active' is damaged or missing, so it is not known which revision is live. Choose the one that should be live: run {history}, then {rollback}.",
            ChangeOutcome.PointerIsFolder =>
                $"'active' in the data directory is a folder. Remove it, then choose the live revision: {history}, then {rollback}.",
            ChangeOutcome.ActiveUnreadable =>
                $"the active revision {root.GetProperty("revision").GetInt64()} cannot be read: {Sentence(AdminText.Text(root, "reason"))} Go back to an earlier one: run {history}, then {rollback}.",
            // Another revision would not help here, so none is offered.
            ChangeOutcome.StoreUnreadable =>
                $"{(Number(root, "content_of") is { } old ? $"revision {old}" : Number(root, "revision") is { } number ? $"the active revision {number}" : "'active'")} cannot be read: {AdminText.Text(root, "reason")}. Check the permissions and the disk of the data directory. The log of the server says more.",
            ChangeOutcome.NeedsRestart =>
                $"the server serves {(Number(root, "compared_with") is { } served ? $"revision {served}" : "no revision")}, but revision {root.GetProperty("revision").GetInt64()} is active in the data directory. Restart the server, then run {program.Of("status")}.",
            _ => null,
        };
    }

    /// <summary>The warnings, and directly under them the line that counts them.</summary>
    private static void Verdict(StringBuilder text, string[] warnings, string then)
    {
        if (warnings.Length == 0)
        {
            text.Append($"Valid. {then}\n");
            return;
        }
        text.Append("Warnings:\n").AppendJoin('\n', warnings);
        text.Append($"\nValid, {DraftWords.Counted(warnings.Length, "warning")}. {then}\n");
    }

    private static string Checked(JsonElement root)
    {
        var silent = Names(root, "sources");
        return silent.Length == 0
            ? "Tables, columns and styles were checked. No map was drawn.\n"
            : $"No map was drawn. The tables of {Named(silent)} were not checked, because {(silent.Length == 1 ? "it does" : "they do")} not answer.\n";
    }

    private static string Named(string[] sources) =>
        $"{(sources.Length == 1 ? "source" : "sources")} {string.Join(", ", sources)}";

    private static string Sentence(string reason) => reason.EndsWith('.') ? reason : reason + ".";

    private static long? Number(JsonElement root, string name) => AdminText.Maybe(root, name)?.GetInt64();

    /// <summary>A text of several lines, each made safe by itself.</summary>
    private static string Block(JsonElement root, string name) =>
        string.Join(
            '\n',
            (root.GetProperty(name).GetString() ?? throw new JsonException()).Split('\n').Select(Draft.Visible)
        );

    private static string[] Names(JsonElement root, string name) =>
        [
            .. root.GetProperty(name)
                .EnumerateArray()
                .Select(n => Draft.Visible(n.GetString() ?? throw new JsonException())),
        ];

    /// <summary>Errors or warnings, one line each, with their place in the document if they have one.</summary>
    private static string[] Lines(JsonElement root, string name, string? file) =>
        [
            .. root.GetProperty(name)
                .EnumerateArray()
                .Select(e =>
                {
                    var line = e.GetProperty("line").GetInt32();
                    var message = AdminText.Text(e, "message");
                    return line == 0
                        ? message
                        : $"{file ?? "standard input"}:{line}:{e.GetProperty("column").GetInt32()}: {message}";
                }),
        ];
}
