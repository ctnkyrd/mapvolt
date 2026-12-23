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
    // A column is never wider, so that one long name cannot grow every row. A longer name only shifts its own.
    private const int WidestName = 60;

    /// <exception cref="JsonException">As well as other errors of reading: the answer has another form.</exception>
    public static string Status(JsonElement root, ProgramName program)
    {
        var state = Text(root, "state");
        if (state == "starting")
        {
            return $"The server is still starting. Run {program.Of("status")} again in a moment.\n";
        }
        if (state == "unreadable")
        {
            return Unreadable(root, program);
        }
        var number = root.GetProperty("revision").GetInt64();
        if (number == 0)
        {
            return $"No revision is active yet, so the server has no layers. Apply a document: {program.Of("apply mapvolt.yaml")}\n";
        }
        var stored = Maybe(root, "stored") is { } at ? $" (stored {Time(at, "yyyy-MM-dd HH:mm:ss")} UTC)" : "";
        var of = Maybe(root, "content_of") is { } from ? $", with the content of revision {from.GetInt64()}" : "";
        var text = new StringBuilder($"Revision {number} is active{stored}{of}.\nServer: {state}\n");
        if (Maybe(root, "keys") is not null)
        {
            text.Append($"Keys: {Text(root, "keys")}\n");
        }
        Sources(text, root.GetProperty("sources"));
        Layers(text, root.GetProperty("layers"));
        return text.ToString();
    }

    private static string Unreadable(JsonElement root, ProgramName program)
    {
        var (history, rollback) = (program.Of("history"), program.Of("rollback N"));
        switch (Maybe(root, "pointer") is { } pointer ? pointer.GetString() : null)
        {
            case "folder":
                return $"'active' in the data directory is a folder. Remove it, then choose the live revision: {history}, then {rollback}.\n";
            case not null:
                return $"The file 'active' is damaged or missing. Choose the revision that should be live: {history}, then {rollback}.\n";
        }
        var number = Maybe(root, "number") is { } given ? $" {given.GetInt64()}" : "";
        var reason = Text(root, "reason");
        var stop = reason.EndsWith('.') ? "" : "."; // a message of the system has none
        return $"The active revision{number} cannot be read: {reason}{stop} The server serves no layers and does not choose another revision. Go back with {rollback} ({history} lists them), or restore the files from a backup and restart the server.\n";
    }

    private static void Sources(StringBuilder text, JsonElement sources)
    {
        var rows = sources.EnumerateArray().Select(s => (Name: Text(s, "name"), Source: s)).ToList();
        if (rows.Count == 0)
        {
            return;
        }
        text.Append("\nSources:\n");
        var width = Math.Min(WidestName, rows.Max(r => r.Name.Length));
        foreach (var (name, source) in rows)
        {
            var says = Text(source, "state") switch
            {
                "answers" => "answers",
                "in_doubt" => "did not answer a request. The server is asking it now.",
                "silent" =>
                    $"does not answer since {Since(source)} UTC. It is asked again every {SnapshotLoader.RetryEvery.TotalSeconds} s.",
                "failing" => $"has answered only with errors since {Since(source)} UTC.",
                _ => throw new JsonException(),
            };
            text.Append($"  {name.PadRight(width)}  {says}\n");
        }
    }

    private static string Since(JsonElement source) => Time(source.GetProperty("since"), "HH:mm:ss");

    private static void Layers(StringBuilder text, JsonElement layers)
    {
        var rows = layers
            .EnumerateArray()
            .Select(l =>
                (
                    Name: Text(l, "name"),
                    Open: Text(l, "open"),
                    State: Maybe(l, "reason") is null ? "ok" : $"cannot be drawn: {Text(l, "reason")}"
                )
            )
            .ToList();
        var off = rows.Count(r => r.State != "ok");
        text.Append($"\nLayers: {rows.Count}{(off == 0 ? "" : $", {off} cannot be drawn")}\n");
        if (rows.Count == 0)
        {
            return;
        }
        var width = Math.Clamp(rows.Max(r => r.Name.Length), "Layer".Length, WidestName);
        foreach (var (name, open, state) in rows.Prepend(("Layer", "Public", "State")))
        {
            text.Append($"  {name.PadRight(width)}  {open, -6}  {state}\n");
        }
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
                    : $"'active' is damaged or missing, so no revision is marked active. Make one live with {repair}.\n"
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
