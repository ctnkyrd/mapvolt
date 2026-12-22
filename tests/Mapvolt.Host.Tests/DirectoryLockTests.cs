using System.Runtime.CompilerServices;
using Mapvolt.Config.Tests;
using static Mapvolt.Host.Tests.StartTexts;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A server without a document holds the lock of its directory as long as it runs. Where that is not possible, it does
/// not start.
/// </summary>
[Trait("Package", "Start")]
public sealed class DirectoryLockTests : IDisposable
{
    private readonly RevisionFolder _folder = new();

    private string Data => _folder.Path;

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task A_second_server_on_the_same_directory_is_refused_and_after_a_kill_the_next_one_starts()
    {
        _folder.ApplyMany("one");
        await using var first = await HostProcess.StartWithAsync(["--data-dir", Data]);

        Assert.Equal(Held(Data) + "\n", await HostProcess.RefusedAsync(["--data-dir", Data]));
        Assert.Equal((200, """{"status":"ready"}""", "none"), await GetAsync(first.Client, "/health/ready"));

        await first.KillAsync();
        await using var next = await HostProcess.StartWithAsync(["--data-dir", Data]);
        Assert.Equal("1", (await GetAsync(next.Client, AccessHost.WmsCapabilities)).Revision);
    }

    /// <summary>The lock is held as long as the server lives, also if nothing in the program looks at it, and no longer.</summary>
    [Fact]
    public async Task The_lock_goes_with_the_server()
    {
        await using (MapvoltHost.Build(["serve", "--listen", "127.0.0.1:0", "--data-dir", Data]))
        {
            Assert.Equal(Held(Data), Refused("--data-dir", Data));
        }

        await using (var host = await RunningHost.StartAsync(data: Data))
        {
            Collect();
            Assert.Equal(Held(Data), Refused("--data-dir", Data));
            Assert.Equal(200, (await GetAsync(host.Client, "/health/ready")).Status);
        }

        // A start that is refused because of the directory itself leaves no lock behind.
        Directory.Delete(_folder.File("revisions"));
        _folder.Write("revisions", "in the way");
        Assert.StartsWith(NotUsable(Data, "").Split(": .")[0], Refused("--data-dir", Data), StringComparison.Ordinal);
        File.Delete(_folder.File("revisions"));
        RevisionFolder.Writer(_folder.Open()).Dispose();

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Collect()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    [Fact]
    public async Task Locks_that_do_nothing_are_refused()
    {
        var variables = new Dictionary<string, string> { ["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"] = "1" };

        Assert.Equal(
            $"{Data}: file locks do nothing in this directory, so a second server could use it at the same time. This server "
                + "does not start. Use a local folder or a Docker volume, not a network share, and remove "
                + "DOTNET_SYSTEM_IO_DISABLEFILELOCKING if it is set.\n",
            await HostProcess.RefusedAsync(["--data-dir", Data], variables)
        );
    }

    [Fact]
    public async Task A_directory_that_this_user_cannot_write_is_refused()
    {
        Assert.False(Environment.IsPrivilegedProcess, "Run this test as a normal user: root may write everywhere.");
        RevisionFolder.SetMode(Data, writable: false);
        var below = _folder.File("data");

        Assert.Equal(NotUsable(below, "no permission") + "\n", await HostProcess.RefusedAsync(["--data-dir", below]));
        Assert.Equal(NotUsable(Data, "no permission"), Refused("--data-dir", Data));

        RevisionFolder.SetMode(Data, writable: true);
        _folder.Write("data", "a file"); // the reason is that of the system, without its last period
        var parts = NotUsable(below, "|").Split('|');
        var line = Refused("--data-dir", below);
        Assert.StartsWith(parts[0], line, StringComparison.Ordinal);
        Assert.EndsWith(parts[1], line, StringComparison.Ordinal);
        Assert.Matches("[^.]$", line[..^parts[1].Length]);
        Assert.Equal("a file", await File.ReadAllTextAsync(below, TestContext.Current.CancellationToken));
    }

    /// <summary>A folder can have any name. It must not clear the screen, look like a line of ours, or show a key.</summary>
    [Fact]
    public async Task A_path_that_a_terminal_would_obey_is_shown_with_numbers()
    {
        var key = TestKey.Make(new Random(4731)).Key;
        var data = _folder.File($"a\u001b[2J\u202e\nmapvolt: b {key}");
        Directory.CreateDirectory(data);
        _folder.ApplyMany("one");
        foreach (var entry in new[] { "active", "revisions" }) // without a revision such a long path stops the start
        {
            Directory.Move(_folder.File(entry), Path.Combine(data, entry));
        }
        await using (var host = await HostProcess.StartWithAsync(["--data-dir", data]))
        {
            Check(host.Output, ", active revision 1.");
            Check(await HostProcess.RefusedAsync(["--data-dir", data]), " another process holds the lock ");
        }

        void Check(string text, string what)
        {
            var line = Assert.Single(text.Split('\n'), l => l.Contains(what, StringComparison.Ordinal));
            Assert.Contains($@"{_folder.Path}/a\u001B[2J\u202E\u000Amapvolt: b mvk1_*", line, StringComparison.Ordinal);
            Assert.DoesNotContain("\u001b", text, StringComparison.Ordinal);
            Assert.DoesNotContain(key[5..], text, StringComparison.Ordinal);
        }
    }
}
