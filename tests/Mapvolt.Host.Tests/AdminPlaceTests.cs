using System.Diagnostics;
using Mapvolt.Config.Tests;
using static Mapvolt.Host.Tests.StartTexts;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The commands reach a server through <c>admin/socket</c> in its data directory, and through nothing else. Where that
/// is not possible the maps are served all the same, and nothing that is not ours is deleted or changed.
/// </summary>
[Trait("Package", "Admin")]
public sealed class AdminPlaceTests : IDisposable
{
    private const string InTheWay = "'admin' in the data directory is not the folder of a server. Remove it";
    private const string NotMade =
        "the server cannot make the folder 'admin' in the data directory. Check free space, and that the user of the "
        + "server may write there (user 1654 in the image)";
    private const string NoRight =
        "the server made the folder 'admin' but has no right to use it. Start the server with umask 0077 or 0022";
    private const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode Everybody = (UnixFileMode)0x1FF; // 0777

    private readonly AdminRig _rig = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _rig.Dispose();

    private static void SetMode(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }
    }

    /// <summary>The server says once why, serves its revision and leaves no folder of its own.</summary>
    private static async Task ServesWithoutCommandsAsync(HostProcess host, string reason)
    {
        Assert.Equal("1", (await GetAsync(host.Client, AccessHost.WmsCapabilities)).Revision);
        var line = Assert.Single(Logged(host.Output, "warn"), l =>
            l.StartsWith("Commands cannot", StringComparison.Ordinal)
        );
        Assert.Equal($"Commands cannot reach this server: {reason}. Maps are served as usual.", line);
    }

    /// <summary>The folder is what protects the socket, so its mode does not depend on the shell that started the server.</summary>
    [Theory]
    [InlineData("umask 0")]
    [InlineData("umask 022")]
    [InlineData("umask 077; chmod g+s \"$3\"")]
    public async Task The_folder_is_closed_to_others_and_goes_before_the_lock(string shell)
    {
        _rig.Folder.ApplyMany("one");
        await using var host = await _rig.ServeAsync(shell: shell);

        Assert.StartsWith("Revision 1 is active", await _rig.AnswerAsync("status"), StringComparison.Ordinal);
        Assert.Equal([_rig.Socket], Directory.GetFileSystemEntries(_rig.Admin));
        // Below a folder with the set-group bit, Linux hands that bit on. It gives nobody a right.
        Assert.Equal(Owner, _rig.Folder.Mode("admin") & Everybody);
        Assert.DoesNotContain("Commands cannot", host.Output, StringComparison.Ordinal);

        // The next server may take the directory as soon as the lock is free, so nothing may be removed after that.
        var stop = host.StopAsync();
        IDisposable? free;
        while ((free = _rig.Folder.Open().TryOpenWriter().Writer) is null)
        {
            await Task.Delay(1, Ct);
        }
        Assert.False(Path.Exists(_rig.Admin));
        free.Dispose();
        await stop;
        Assert.Equal(0, host.ExitCode);
        Assert.Equal(AdminRig.NoServer(_rig.Data), await _rig.FailsAsync("status"));
    }

    [Fact]
    public async Task A_folder_that_its_owner_cannot_write_gives_no_socket()
    {
        _rig.Folder.ApplyMany("one");
        await using var host = await _rig.ServeAsync(shell: "umask 0277");

        await ServesWithoutCommandsAsync(host, NoRight);
        Assert.False(Path.Exists(_rig.Admin));
    }

    [Fact]
    public async Task What_a_killed_server_left_is_replaced()
    {
        _rig.Folder.ApplyMany("one");
        await using (var host = await _rig.ServeAsync())
        {
            await host.KillAsync();
        }
        Assert.True(Path.Exists(_rig.Socket));
        Assert.Equal(AdminRig.NoServer(_rig.Data), await _rig.FailsAsync("status"));
        SetMode(_rig.Admin, Everybody);

        await using var next = await _rig.ServeAsync();

        Assert.StartsWith("Revision 1 is active", await _rig.AnswerAsync("status"), StringComparison.Ordinal);
        Assert.Equal(Owner, _rig.Folder.Mode("admin") & Everybody);
    }

    /// <summary>A copy of the directory holds everything, also what belongs to the running server.</summary>
    [Fact]
    public async Task Each_command_reaches_the_server_of_its_own_directory()
    {
        _rig.Folder.ApplyMany("one", "two");
        _rig.MoveTo("a");
        var (first, copy) = (_rig.Data, _rig.Folder.File("b"));
        await using var one = await _rig.ServeAsync();
        using (var cp = Process.Start("cp", ["-Rp", first, copy])) // some systems copy a socket, others leave it out
        {
            await cp.WaitForExitAsync(Ct);
        }
        _rig.Data = copy;
        await File.WriteAllTextAsync(Path.Combine(copy, "active"), "1\n", Ct);
        Assert.Equal(AdminRig.NoServer(copy), await _rig.FailsAsync("status"));

        await using var two = await _rig.ServeAsync();

        Assert.StartsWith("Revision 1 is active", await _rig.AnswerAsync("status"), StringComparison.Ordinal);
        Assert.StartsWith(
            "Revision 2 is active",
            await _rig.AnswerAsync("status", "--data-dir", first),
            StringComparison.Ordinal
        );
        await two.StopAsync();
        Assert.StartsWith(
            "Revision 2 is active",
            await _rig.AnswerAsync("--data-dir", first, "status"),
            StringComparison.Ordinal
        );
    }

    /// <summary>The system counts bytes and not letters. The command finds the same reason as the server.</summary>
    [Theory]
    [InlineData('a', 0, false)]
    [InlineData('a', 1, true)]
    [InlineData('ü', 0, false)]
    [InlineData('ü', 2, true)]
    public async Task The_longest_path_works_and_a_longer_one_is_explained(char letter, int more, bool isTooLong)
    {
        var left = AdminRig.MostBytes + more - _rig.Data.Length - 1;
        var name = letter == 'a' ? new string('a', left) : (left % 2 == 1 ? "a" : "") + new string('ü', left / 2);
        var data = _rig.Folder.File(name);
        _rig.Folder.ApplyMany("one");
        _rig.MoveTo(name);

        await using var host = await _rig.ServeAsync();

        if (isTooLong)
        {
            await ServesWithoutCommandsAsync(host, AdminRig.TooLong(data));
            Assert.Equal(
                $"mapvolt: No command can reach a server in the data directory {data}: {AdminRig.TooLong(data)}. Nothing "
                    + "was changed.\n",
                await _rig.FailsAsync("history")
            );
        }
        else
        {
            Assert.StartsWith("Revision 1 is active", await _rig.AnswerAsync("status"), StringComparison.Ordinal);
        }
    }

    /// <summary>Nobody could ever apply a first revision here, so such a server is of no use.</summary>
    [Fact]
    public async Task Without_a_revision_and_without_a_socket_the_server_does_not_start()
    {
        _rig.Folder.Write("admin", "in the way");

        var refused = await _rig.RunAsync(
            new Dictionary<string, string> { ["MAPVOLT_CONFIG"] = "" },
            "serve",
            "--listen",
            "127.0.0.1:0"
        );

        Assert.Equal(1, refused.Code);
        Assert.Equal(
            $"mapvolt: The server did not start: no revision is active, and no command could reach it to apply one: {InTheWay}.\n",
            refused.Error
        );
        Assert.DoesNotContain("listening", refused.Text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// No map is served here, so the log must not say so. The server stays, because its state is told on the public address.
    /// The command sees only the reason.
    /// </summary>
    [Theory]
    [InlineData("revisions/000002.yaml")]
    [InlineData("active")]
    public async Task Without_a_socket_and_with_an_unreadable_revision_the_log_names_both(string damaged)
    {
        _rig.Folder.ApplyMany("one", "two");
        _rig.Folder.Write(damaged, "x");
        _rig.Folder.Write("admin", "in the way");

        await using var host = await _rig.ServeAsync(untilReady: false);

        await host.UntilWrittenAsync("Commands cannot");
        Assert.Equal(
            [
                $"Commands cannot reach this server: {InTheWay}. It serves no layers, because the active revision cannot be "
                    + "read. Restore the files from a backup and restart the server.",
            ],
            Logged(host.Output, "warn")
        );
        Assert.Equal((503, """{"status":"unreadable"}""", "none"), await GetAsync(host.Client, "/health/ready"));
        Assert.Equal(
            $"mapvolt: No command can reach a server in the data directory {_rig.Data}: {InTheWay}. Nothing was changed.\n",
            await _rig.FailsAsync("status")
        );
    }

    /// <summary>Whatever stands in the place of the folder stays as it is, and what a link leads to as well.</summary>
    [Theory]
    [InlineData("a file")]
    [InlineData("a link to a file")]
    [InlineData("a link to a folder")]
    [InlineData("a link to nothing")]
    [InlineData("a folder with a file")]
    [InlineData("a folder for the socket")]
    public async Task Nothing_foreign_in_the_place_is_deleted_or_changed(string what)
    {
        _rig.Folder.ApplyMany("one");
        _rig.Folder.Write("target/file", "kept");
        SetMode(_rig.Folder.File("target"), Everybody);
        switch (what)
        {
            case "a file":
                _rig.Folder.Write("admin", "mine");
                break;
            case "a folder with a file":
                _rig.Folder.Write("admin/notes", "mine");
                break;
            case "a folder for the socket":
                _rig.Folder.Write("admin/socket/notes", "mine");
                break;
            default:
                var end = what[(what.LastIndexOf(' ') + 1)..];
                var target =
                    end == "file" ? "target/file"
                    : end == "folder" ? "target"
                    : "nothing";
                File.CreateSymbolicLink(_rig.Admin, _rig.Folder.File(target));
                break;
        }
        var before = Everything();

        await using (var host = await _rig.ServeAsync())
        {
            await ServesWithoutCommandsAsync(host, InTheWay);
            var error = await _rig.FailsAsync("status");
            if (!what.StartsWith("a folder", StringComparison.Ordinal))
            {
                Assert.Equal(
                    $"mapvolt: No command can reach a server in the data directory {_rig.Data}: {InTheWay}. Nothing was "
                        + "changed.\n",
                    error
                );
            }
            await host.StopAsync();
        }

        Assert.Equal(before, Everything());
        Assert.Equal(Everybody, _rig.Folder.Mode("target"));

        // Each entry with where it leads to or what it holds. Only the lock is not read.
        string[] Everything() =>
            [
                .. new DirectoryInfo(_rig.Data)
                    .EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
                    .Where(e => e.Name != "lock")
                    .Select(e =>
                        $"{e.FullName} {e.LinkTarget ?? (e is FileInfo ? File.ReadAllText(e.FullName) : "folder")}"
                    )
                    .Order(StringComparer.Ordinal),
            ];
    }

    /// <summary>In our own folder the name is ours. Only the link goes, never what it leads to.</summary>
    [Theory]
    [InlineData("target/file")]
    [InlineData("target")]
    [InlineData("nothing")]
    public async Task A_link_in_the_place_of_the_socket_is_removed_and_not_followed(string target)
    {
        _rig.Folder.ApplyMany("one");
        _rig.Folder.Write("target/file", "kept");
        SetMode(_rig.Folder.File("target"), Everybody);
        Directory.CreateDirectory(_rig.Admin);
        File.CreateSymbolicLink(_rig.Socket, _rig.Folder.File(target));

        await using var host = await _rig.ServeAsync();

        Assert.StartsWith("Revision 1 is active", await _rig.AnswerAsync("status"), StringComparison.Ordinal);
        Assert.Null(new FileInfo(_rig.Socket).LinkTarget);
        Assert.Equal("kept", await File.ReadAllTextAsync(_rig.Folder.File("target/file"), Ct));
        Assert.Equal(Everybody, _rig.Folder.Mode("target"));
        Assert.False(Path.Exists(_rig.Folder.File("nothing")));
    }

    [Fact]
    public async Task A_directory_that_takes_no_new_folder_serves_maps_without_commands()
    {
        Assert.False(Environment.IsPrivilegedProcess, "Run this test as a normal user: root may write everywhere.");
        _rig.Folder.ApplyMany("one");
        RevisionFolder.SetMode(_rig.Data, writable: false);

        await using var host = await _rig.ServeAsync();

        await ServesWithoutCommandsAsync(host, NotMade);
    }

    /// <summary>With a document the server does not hold the directory, so it may not leave anything there.</summary>
    [Fact]
    public async Task A_server_with_a_document_takes_no_commands()
    {
        _rig.Folder.Write("documents/m.yaml", "version: 1\n");
        await using var host = await HostProcess.StartWithAsync([
            "--config",
            _rig.Folder.File("documents/m.yaml"),
            "--data-dir",
            _rig.Data,
        ]);

        Assert.Equal([_rig.Folder.File("documents")], Directory.GetFileSystemEntries(_rig.Data));
        Assert.DoesNotContain("Commands cannot", host.Output, StringComparison.Ordinal);
        Assert.Equal(AdminRig.NoServer(_rig.Data), await _rig.FailsAsync("show"));
    }
}
