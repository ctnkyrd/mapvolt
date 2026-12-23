namespace Mapvolt.Host.Tests;

/// <summary>What a start with a directory of revisions says when it is refused, and small helpers for such starts.</summary>
internal static class StartTexts
{
    public static string Held(string directory) =>
        $"{directory}: another process holds the lock of this directory, a server or a command that changes its revisions, "
        + "so this server does not start. Stop the other one, or give this server its own directory with --data-dir. Do "
        + "not delete the file 'lock': the lock goes with the process, not with the file.";

    public static string NotUsable(string directory, string reason) =>
        $"{directory}: this user cannot create or open the directory of revisions: {reason}. Set --data-dir or "
        + "MAPVOLT_DATA_DIR to a folder that this user can write, or start with --config. In a container, the folder must "
        + "belong to user 1654.";

    public static string HoldsRevisions(string directory) =>
        $"{directory}: this directory holds revisions, and --config would serve another document than its active one. Start "
        + "without --config or MAPVOLT_CONFIG, or set --data-dir to another folder.";

    /// <summary>The one line of a start in this process that is refused.</summary>
    public static string Refused(params string[] args) =>
        Assert.Single(
            Assert
                .Throws<StartupRefusedException>(() => MapvoltHost.Build(["serve", "--listen", "127.0.0.1:0", .. args]))
                .Lines
        );

    public static async Task<(int Status, string Text, string Revision)> GetAsync(HttpClient client, string path)
    {
        using var answer = await client.GetAsync(path, TestContext.Current.CancellationToken);
        var read = await Answer.OfAsync(answer);
        return (read.Status, read.Body, read.Revision); // "none" without the header
    }

    /// <summary>The lines of the log with this level, such as <c>warn</c>, without time, level and category.</summary>
    public static string[] Logged(string output, string level) =>
        [
            .. output
                .Split('\n')
                .Where(l => l.Contains($"Z {level} ", StringComparison.Ordinal))
                .Select(l => l[(l.IndexOf(": ", StringComparison.Ordinal) + 2)..]),
        ];
}
