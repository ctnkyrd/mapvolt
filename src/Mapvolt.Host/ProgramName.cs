using Mapvolt.Config;

namespace Mapvolt.Host;

/// <summary>
/// A command as the user can type it: the way this program was started, and the data directory if the option named it.
/// </summary>
internal sealed class ProgramName(string? directory = null)
{
    public static bool IsInContainer =>
        IsStartedByDotnet && Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";

    private static bool IsStartedByDotnet => Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet";

    private static string Library => Quoted(Path.Combine(AppContext.BaseDirectory, "mapvolt.dll"));

    public string Of(string command) =>
        $"{Started()} {command}{(directory is null ? "" : $" --data-dir {Quoted(Draft.Visible(directory))}")}";

    /// <summary>
    /// A command on the start page. Everybody can read it, so outside a container it names no folder of this machine.
    /// In a container it is one for the container that the page tells how to start.
    /// </summary>
    public static string OnPage(string command, bool readsInput = false) =>
        IsInContainer ? $"{Exec(readsInput ? "-i mapvolt" : "mapvolt")} {command}" : $"mapvolt {command}";

    private static string Started() =>
        !IsStartedByDotnet ? "mapvolt"
        : IsInContainer ? Exec("-i <container>")
        : $"dotnet {Library}";

    private static string Exec(string container) => $"docker exec {container} dotnet {Library}";

    /// <summary>As a shell reads it back: in single quotes, unless no sign of it can mean something to one.</summary>
    public static string Quoted(string path) =>
        path.All(c => char.IsAsciiLetterOrDigit(c) || "/._-+,:=@%".Contains(c, StringComparison.Ordinal))
            ? path
            : $"'{path.Replace("'", @"'\''", StringComparison.Ordinal)}'";
}
