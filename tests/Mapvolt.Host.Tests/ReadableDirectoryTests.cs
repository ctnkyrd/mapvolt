using Mapvolt.Config.Tests;
using static Mapvolt.Host.Tests.StartTexts;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The folder of the data directory comes from the operator, so the log shows it as it is, also when a database or a user
/// has a name that is in it: <c>/var/lib/mapvolt</c> and a database <c>mapvolt</c>. The built program runs.
/// </summary>
public sealed class ReadableDirectoryTests : IDisposable
{
    private const string Document = """
        version: 1
        sources: { city: { type: postgis, connection: "env:CITY_DB" } }
        layers: { roads: { source: city, table: t.roads } }
        """;

    private readonly RevisionFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task The_folder_is_readable_when_a_database_has_a_name_that_is_in_it()
    {
        _folder.WriteRevision(1, null, Document);
        _folder.Write("active", "1\n");
        var path = Path.GetFullPath(_folder.Path);
        var name = Path.GetFileName(path)[..6];
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, (UnixFileMode)Convert.ToInt32("702", 8));
        }
        var variables = new Dictionary<string, string>
        {
            ["CITY_DB"] = $"Host=127.0.0.1;Port=1;Database={name};Username={name}",
        };

        await using var host = await HostProcess.StartWithAsync(["--data-dir", path], variables);
        await host.StopAsync();

        Assert.Contains($"Revisions: {path}, active revision 1.", Logged(host.Output, "info"));
        Assert.Contains(Logged(host.Output, "warn"), line =>
            line.StartsWith($"Revisions: {path} can be changed by every user", StringComparison.Ordinal)
        );
    }
}
