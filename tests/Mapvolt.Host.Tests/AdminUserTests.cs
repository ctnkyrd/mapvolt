using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Mapvolt.Host.Tests;

/// <summary>
/// Who may give commands: the user of the server and root. The folder keeps others out, and where it does not, as in some
/// mounted folders, both ends ask the system who the other one is. A second user exists only on the machines of CI.
/// </summary>
[Trait("Package", "Admin")]
[UnsupportedOSPlatform("windows")]
public sealed class AdminUserTests : IDisposable
{
    private const UnixFileMode Everybody = (UnixFileMode)0x1FF; // 0777

    /// <summary>Connects to the socket in its first argument, asks, and prints what comes back.</summary>
    private const string Client = """
        import socket, sys
        s = socket.socket(socket.AF_UNIX)
        try:
            s.connect(sys.argv[1])
            s.sendall(b"GET /v1/status HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n")
            print("answer", s.makefile("rb").read())
        except OSError as e:
            print("answer" if isinstance(e, (BrokenPipeError, ConnectionResetError)) else "refused", b"")
        """;

    /// <summary>Makes the folder of a server, listens there once, and prints what it was sent.</summary>
    private const string Server = """
        import os, socket, sys
        os.umask(0)
        os.mkdir(sys.argv[1])
        s = socket.socket(socket.AF_UNIX)
        s.bind(sys.argv[1] + "/socket")
        s.listen()
        print("ready", flush=True)
        print("sent", s.accept()[0].makefile("rb").read())
        """;

    private readonly AdminRig _rig = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _rig.Dispose();

    private static void NeedsAnotherUser() =>
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" && OperatingSystem.IsLinux(),
            "This test runs programs as another user, so it runs only on the machines of CI."
        );

    [Fact]
    public async Task Another_user_gets_no_answer_even_where_the_folder_lets_him_in()
    {
        NeedsAnotherUser();
        _rig.Folder.ApplyMany("one");
        File.SetUnixFileMode(_rig.Data, Everybody);
        await using var host = await _rig.ServeAsync();
        string[] stranger = ["-n", "-u", "nobody", "python3", "-c", Client, _rig.Socket];

        Assert.Equal("refused b''\n", (await _rig.RunAsync("sudo", stranger)).Text);
        File.SetUnixFileMode(_rig.Admin, Everybody);
        File.SetUnixFileMode(_rig.Socket, Everybody);
        Assert.Equal("answer b''\n", (await _rig.RunAsync("sudo", stranger)).Text);

        Assert.StartsWith("Revision 1 is active", await _rig.AnswerAsync("status"), StringComparison.Ordinal);
        Assert.StartsWith(
            "answer b'HTTP/1.1 200",
            (await _rig.RunAsync("python3", ["-c", Client, _rig.Socket])).Text,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task A_server_of_another_user_is_not_asked()
    {
        NeedsAnotherUser();
        File.SetUnixFileMode(_rig.Data, Everybody);
        var start = new ProcessStartInfo("sudo", ["-n", "-u", "nobody", "python3", "-c", Server, _rig.Admin])
        {
            RedirectStandardOutput = true,
        };
        using var server = Process.Start(start)!;
        Assert.Equal("ready", await server.StandardOutput.ReadLineAsync(Ct));
        using var folder = new Removed(_rig.Admin);
        var id = (await _rig.RunAsync("id", ["-u", "nobody"])).Text.Trim();

        Assert.Equal(
            $"mapvolt: The server of this data directory runs as another user (user id {id}). Nothing was sent, so nothing "
                + "changed. Run the command as that user.\n",
            await _rig.FailsAsync("status")
        );

        Assert.Equal("sent b''", await server.StandardOutput.ReadLineAsync(Ct));
        await server.WaitForExitAsync(Ct);
    }

    /// <summary>A folder of another user. The clean-up of the rig changes modes, which only the owner may do.</summary>
    private sealed record Removed(string Folder) : IDisposable
    {
        public void Dispose() => Directory.Delete(Folder, recursive: true);
    }

    [Fact]
    public async Task Root_is_heard_and_reads_whose_server_it_is()
    {
        NeedsAnotherUser();
        _rig.Folder.ApplyMany("one");
        await using var host = await _rig.ServeAsync();
        var runtime = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        var program = Path.Combine(AppContext.BaseDirectory, "mapvolt");

        var ran = await _rig.RunAsync(
            "sudo",
            ["-n", "env", $"DOTNET_ROOT={runtime}", program, "status", "--data-dir", _rig.Data]
        );

        var id = (await _rig.RunAsync("id", ["-u"])).Text.Trim();
        Assert.Equal((0, $"mapvolt: note: the server runs as user id {id}.\n"), (ran.Code, ran.Error));
        Assert.StartsWith("Revision 1 is active", ran.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_folder_that_this_user_may_not_open_is_named()
    {
        Assert.False(Environment.IsPrivilegedProcess, "Run this test as a normal user: root may go everywhere.");
        _rig.Folder.ApplyMany("one");
        await using var host = await _rig.ServeAsync();
        File.SetUnixFileMode(_rig.Admin, UnixFileMode.None);

        Assert.Equal(
            $"mapvolt: You have no right to open the folder 'admin' in the data directory {_rig.Data}. Run the command as "
                + "the user that runs the server. Nothing was changed.\n",
            await _rig.FailsAsync("status")
        );
        File.SetUnixFileMode(_rig.Admin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
