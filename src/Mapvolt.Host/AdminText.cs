using System.Globalization;
using System.Text;
using System.Text.Json;
using Mapvolt.Config;

namespace Mapvolt.Host;

/// <summary>
/// The answers of a server as a command prints them. A field that is not known is left unread. An answer of another
/// form throws, and then nothing of it is printed. Every text of the server is made safe for a terminal.
/// </summary>
internal static class AdminText
{
    /// <exception cref="JsonException">As well as other errors of reading: the answer has another form.</exception>
    public static string Status(JsonElement root, ProgramName program)
    {
        if (Text(root, "state") == "starting")
        {
            return $"The server is still starting. Run {program.Of("status")} again in a moment.\n";
        }
        var number = root.GetProperty("revision").GetInt64();
        if (number == 0)
        {
            return $"No revision is active yet, so the server has no layers. Apply a document: {program.Of("apply mapvolt.yaml")}\n";
        }
        var stored = Maybe(root, "stored") is { } at ? $" (stored {Time(at, "yyyy-MM-dd HH:mm:ss")} UTC)" : "";
        var of = Maybe(root, "content_of") is { } from ? $", with the content of revision {from.GetInt64()}" : "";
        return $"Revision {number} is active{stored}{of}.\n";
    }

    public static string History(JsonElement root, ProgramName program)
    {
        var text = new StringBuilder();
        if (Maybe(root, "pointer") is { } pointer)
        {
            var repair = program.Of("rollback N");
            text.Append(
                pointer.GetString() == "folder"
                    ? $"'active' is a folder, so no revision is marked active. Remove it, then run {repair}.\n"
                    : $"'active' is damaged, so no revision is marked active. Make one live with {repair}.\n"
            );
        }
        var revisions = root.GetProperty("revisions");
        if (revisions.GetArrayLength() == 0)
        {
            return text.Append($"No revision is stored yet. Apply a document: {program.Of("apply mapvolt.yaml")}\n")
                .ToString();
        }
        Row("Revision", "Stored (UTC)", "State", "Note");
        foreach (var entry in revisions.EnumerateArray())
        {
            var note = Maybe(entry, "content_of") is { } from ? $"content of {from.GetInt64()}" : "";
            Row(
                $"{entry.GetProperty("number").GetInt64()}",
                Maybe(entry, "stored") is { } at ? Time(at, "yyyy-MM-dd HH:mm:ss") : "-",
                Text(entry, "state"),
                Maybe(entry, "note") is null ? note : Text(entry, "note")
            );
        }
        return text.ToString();

        void Row(string number, string stored, string state, string note) =>
            text.Append($"{number, -8}  {stored, -19}  {state, -12}  {note}".TrimEnd()).Append('\n');
    }

    /// <summary>Why <c>show</c> got no document. Without a number the fault is in the file <c>active</c>.</summary>
    public static string NotShown(JsonElement root, ProgramName program) =>
        Maybe(root, "number") is { } number
            ? $"Revision {number.GetInt64()} cannot be read: {Text(root, "error")}"
            : $"'active' cannot be read, so it is not known which revision is live. Give a number: see {program.Of("history")}.";

    public static string Text(JsonElement at, string name) =>
        Draft.Visible(at.GetProperty(name).GetString() ?? throw new JsonException());

    private static JsonElement? Maybe(JsonElement at, string name) =>
        at.GetProperty(name) is { ValueKind: not JsonValueKind.Null } value ? value : null;

    private static string Time(JsonElement at, string form) =>
        at.GetDateTimeOffset().UtcDateTime.ToString(form, CultureInfo.InvariantCulture);
}
