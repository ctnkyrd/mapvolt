using System.Globalization;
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

    private static string Text(JsonElement at, string name) =>
        Draft.Visible(at.GetProperty(name).GetString() ?? throw new JsonException());

    private static JsonElement? Maybe(JsonElement at, string name) =>
        at.GetProperty(name) is { ValueKind: not JsonValueKind.Null } value ? value : null;

    private static string Time(JsonElement at, string form) =>
        at.GetDateTimeOffset().UtcDateTime.ToString(form, CultureInfo.InvariantCulture);
}
