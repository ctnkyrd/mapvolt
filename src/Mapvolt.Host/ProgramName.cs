using Mapvolt.Config;

namespace Mapvolt.Host;

/// <summary>
/// A command as the user can type it: the way this program was started, and the data directory if the option named it.
/// </summary>
internal sealed class ProgramName(string? directory = null)
{
    public string Of(string command) =>
        $"{Started()} {command}{(directory is null ? "" : $" --data-dir {Quoted(Draft.Visible(directory))}")}";

    private static string Started()
    {
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) != "dotnet")
        {
            return "mapvolt";
        }
        var program = Quoted(Path.Combine(AppContext.BaseDirectory, "mapvolt.dll"));
        return Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true"
            ? $"docker exec -i <container> dotnet {program}"
            : $"dotnet {program}";
    }

    /// <summary>As a shell reads it back: in single quotes, unless no sign of it can mean something to one.</summary>
    public static string Quoted(string path) =>
        path.All(c => char.IsAsciiLetterOrDigit(c) || "/._-+,:=@%".Contains(c, StringComparison.Ordinal))
            ? path
            : $"'{path.Replace("'", @"'\''", StringComparison.Ordinal)}'";
}
