namespace Mapvolt.Host.Tests;

/// <summary>
/// The framework watches appsettings.json by default. Mapvolt has no use for that, and where watchers are forbidden
/// (the sandbox of Homebrew on macOS) the program then hangs at the start without a word.
/// </summary>
public sealed class FileWatcherTests
{
    [Fact]
    public async Task The_program_watches_no_files()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Only Linux lists the watchers of a process (inotify).");
        await using var host = await HostProcess.StartAsync("version: 1\n", new Dictionary<string, string>());

        var open = new DirectoryInfo($"/proc/{host.Id}/fd").GetFiles().Select(file => file.LinkTarget ?? "").ToArray();

        Assert.Contains(open, target => target.StartsWith("socket:", StringComparison.Ordinal)); // the list can be read
        Assert.DoesNotContain(open, target => target.Contains("inotify", StringComparison.Ordinal));
    }
}
