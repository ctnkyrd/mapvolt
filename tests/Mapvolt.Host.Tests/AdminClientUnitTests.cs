namespace Mapvolt.Host.Tests;

/// <summary>What a command does when its own side fails half way.</summary>
[Trait("Package", "Admin")]
public sealed class AdminClientUnitTests : IDisposable
{
    private readonly AdminRig _rig = new();

    public void Dispose() => _rig.Dispose();

    /// <summary>
    /// On macOS the own user is found in the temporary folder, so a command names what to check there. Linux needs no
    /// file for it, so the command is answered.
    /// </summary>
    [Fact]
    public async Task A_temporary_folder_that_takes_no_socket_is_named_where_it_is_needed()
    {
        _rig.Folder.ApplyMany("one");
        await using var host = await _rig.ServeAsync();

        var ran = await _rig.RunAsync(new Dictionary<string, string> { ["TMPDIR"] = "/nowhere-at-all" }, "status");

        if (OperatingSystem.IsLinux())
        {
            Assert.Equal((0, ""), (ran.Code, ran.Error));
            Assert.StartsWith("Revision 1 is active", ran.Text, StringComparison.Ordinal);
            return;
        }
        Assert.Equal(
            (
                1,
                "mapvolt: This system cannot say who runs the server, so the command was not sent. Nothing was changed. "
                    + "Commands work on Linux and macOS. Check TMPDIR and the umask.\n"
            ),
            (ran.Code, ran.Error)
        );
    }

    /// <summary>Both checks of the user compare with this number, so it has to be the one of the system.</summary>
    [Fact]
    public async Task The_own_user_is_the_one_that_the_system_names()
    {
        var id = await _rig.RunAsync("id", ["-u"]);

        Assert.Equal(id.Text.Trim(), $"{PeerUser.Own()}");
    }

    [Fact]
    public async Task A_document_that_cannot_be_written_is_an_error()
    {
        _rig.Folder.ApplyMany("one");
        await using var host = await _rig.ServeAsync();
        using var closed = new MemoryStream([], writable: false);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var code = await Cli.RunAsync(["show", "--data-dir", _rig.Data], output, error, closed);

        Assert.Equal(
            (
                1,
                "",
                "mapvolt: The document could not be written to standard output, so what arrived is incomplete. Do not use it.\n"
            ),
            (code, output.ToString(), error.ToString())
        );
    }
}
