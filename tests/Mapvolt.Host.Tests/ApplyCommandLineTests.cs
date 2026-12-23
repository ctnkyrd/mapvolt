using Mapvolt.Config.Tests;

namespace Mapvolt.Host.Tests;

/// <summary>
/// What <c>apply</c> and <c>rollback</c> say before a server is asked: wrong use, a document that is none, no server. And
/// what <c>status</c> says when the server serves another revision than the active one.
/// </summary>
[Trait("Package", "Admin")]
public sealed class ApplyCommandLineTests : IDisposable
{
    private const string Untouched = "Nothing was changed.";
    private readonly AdminRig _rig = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _rig.Dispose();

    private static async Task<(int Code, string Output, string Error)> OfAsync(string[] args, Stream? input = null)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        return (await Cli.RunAsync(args, output, error, null, input), output.ToString(), error.ToString());
    }

    private const string Number =
        "rollback needs the number of a revision, for example mapvolt rollback 41. List them with mapvolt history.";
    private const string NoDocument =
        "apply needs a document, for example mapvolt apply mapvolt.yaml. Write - to read standard input.";
    private const string Base = "--base takes the number of a revision, as mapvolt plan prints it.";
    private const string Damaged =
        "--base takes a number. If the file 'active' is damaged or missing, run mapvolt history, then mapvolt rollback N.";
    private const string OfApply = "--base is an option of apply only.";
    private const string BaseTwice =
        "--base is given more than once. apply compares with one revision: remove all but one.";
    private const string NoFolder =
        "--data-dir needs a value, for example --data-dir /var/lib/mapvolt. Add the value after --data-dir.";
    private const string NoWait = "--no-wait is not built yet. Leave it out: apply waits until the revision is active.";
    private const string Twice =
        "--data-dir is given more than once. A command takes one data directory: remove all but one.";
    private const string Apply = "apply takes one document, --base and --data-dir only.";
    private const string Rollback = "rollback takes the number of one revision and --data-dir only.";
    private const string Config = "--config is an option of serve. ";
    private const string NoCommands = " A server started with --config takes no commands.";
    private const string Listen = "--listen is an option of serve and health. ";

    [Theory]
    [InlineData("apply", NoDocument)]
    [InlineData("apply|", NoDocument)]
    [InlineData("apply|--base|41", NoDocument)]
    [InlineData("--data-dir=hunter2|apply", NoDocument)]
    [InlineData("rollback", Number)]
    [InlineData("rollback|", Number)]
    [InlineData("rollback|hunter2", Number)]
    [InlineData("rollback|0", Number)]
    [InlineData("rollback|+1", Number)]
    [InlineData("rollback|1.0", Number)]
    [InlineData("rollback|\u0661", Number)]
    [InlineData("rollback|99999999999999999999", Number)]
    [InlineData("rollback|--data-dir|hunter2", Number)]
    [InlineData("rollback|-1", Number)]
    [InlineData("apply|a.yaml|--base|hunter2", Base)]
    [InlineData("apply|--base=0|a.yaml", Base)]
    [InlineData("apply|a.yaml|--base=99999999999999999999", Base)]
    [InlineData("apply|a.yaml|--base", Base)]
    [InlineData("apply|a.yaml|--base=", Base)]
    [InlineData("apply|a.yaml|--base|--data-dir|hunter2", Base)]
    [InlineData("apply|a.yaml|--base|damaged", Damaged)]
    [InlineData("apply|a.yaml|--base|41|--base|hunter2", BaseTwice)]
    [InlineData("apply|--base=41|--base=41|a.yaml", BaseTwice)]
    [InlineData("serve|--base|hunter2", OfApply)]
    [InlineData("serve|--base=hunter2", OfApply)]
    [InlineData("rollback|40|--base|hunter2", OfApply)]
    [InlineData("status|--base|hunter2", OfApply)]
    [InlineData("history|--base=hunter2", OfApply)]
    [InlineData("show|--base|hunter2", OfApply)]
    [InlineData("apply|a.yaml|--no-wait", NoWait)]
    [InlineData("apply|--no-wait|-", NoWait)]
    [InlineData("apply|-|--data-dir|hunter2|--data-dir|hunter2", Twice)]
    [InlineData("--data-dir|hunter2|rollback|40|--data-dir=hunter2", Twice)]
    [InlineData("apply|a.yaml|hunter2", Apply)]
    [InlineData("apply|-|-", Apply)]
    [InlineData("apply|--hunter2|a.yaml", Apply)]
    [InlineData("apply|a.yaml|-hunter2", Apply)]
    [InlineData("apply|a.yaml|--data-dir", NoFolder)]
    [InlineData("rollback|40|--data-dir=", NoFolder)]
    [InlineData("rollback|40|--no-wait", Rollback)]
    [InlineData("rollback|40|hunter2", Rollback)]
    [InlineData("rollback|40|41", Rollback)]
    [InlineData("rollback|--hunter2|40", Rollback)]
    [InlineData("rollback|40|--hunter2=1", Rollback)]
    [InlineData("apply|a.yaml|--config|hunter2", Config + Apply + NoCommands)]
    [InlineData("--config=hunter2|apply|a.yaml", Config + Apply + NoCommands)]
    [InlineData("rollback|40|--config=hunter2", Config + Rollback + NoCommands)]
    [InlineData("--config|hunter2|rollback|40", Config + Rollback + NoCommands)]
    [InlineData("apply|--listen|hunter2|a.yaml", Listen + Apply)]
    [InlineData("--listen|hunter2|apply|a.yaml", Listen + Apply)]
    [InlineData("rollback|40|--listen=hunter2", Listen + Rollback)]
    [InlineData("--listen=hunter2|rollback|40", Listen + Rollback)]
    public async Task Wrong_use_is_64_and_repeats_no_value(string args, string text) =>
        Assert.Equal((64, "", $"mapvolt: {text}\n"), await OfAsync(args.Split('|')));

    [Fact]
    public async Task The_help_has_both_commands()
    {
        string[] lines =
        [
            "mapvolt apply <file | -> [--base <number>] [--data-dir <folder>]",
            "mapvolt rollback <number> [--data-dir <folder>]",
            "apply     Makes a document the active revision, without a restart. - reads standard input.",
            "rollback  Makes the content of an earlier revision active, as a new revision.",
            "          To see first what it changes: mapvolt show 40 | mapvolt plan -",
            "--base <number>      For apply: the revision that plan compared with. Needed once one is active.",
        ];
        foreach (var args in new[] { "--help", "apply|--help", "rollback|40|-h", "--listen|x|apply|--help" })
        {
            var (code, output, error) = await OfAsync(args.Split('|'));

            Assert.Equal((0, ""), (code, error));
            var help = output.Split('\n').Select(l => l.TrimEnd()).ToArray();
            Assert.All(lines, line =>
                Assert.Single(help, h => h.EndsWith(line, StringComparison.Ordinal) && h[..^line.Length].Trim() == "")
            );
        }
    }

    [Fact]
    public async Task A_document_that_cannot_be_read_is_never_sent()
    {
        await using var server = await FalseServer.StartAsync(_rig, "{}");
        const string Large = $"is larger than 4 MB, the most a document may have. {Untouched}";
        const string NotText = $"is not UTF-8 text. Save it as UTF-8. {Untouched}";
        var large = new byte[(4 * 1024 * 1024) + 1];
        Array.Fill(large, (byte)'#');
        byte[] latin = [.. "version: 1 # "u8, 0xFC];
        _rig.Folder.Write("large.yaml", large);
        _rig.Folder.Write("latin.yaml", latin);
        _rig.Folder.Write("closed.yaml", "version: 1\n");
        Directory.CreateDirectory(_rig.Folder.File("folder"));

        await SaysAsync("large.yaml", Large);
        await SaysAsync("latin.yaml", NotText);
        await SaysAsync("missing.yaml", "cannot be read: it does not exist.");
        await SaysAsync("folder", "cannot be read: it is a folder.");
        await SaysAsync("-", Large, large);
        await SaysAsync("-", NotText, latin);
        if (!Environment.IsPrivilegedProcess)
        {
            _rig.Folder.SetReadable("closed.yaml", false);
            await SaysAsync("closed.yaml", "cannot be read: no permission.");
        }
        Assert.Empty(server.Requests);

        async Task SaysAsync(string document, string text, byte[]? input = null)
        {
            var file = document == "-" ? "-" : _rig.Folder.File(document);
            Assert.Equal(
                (1, "", $"mapvolt: Not applied: {(file == "-" ? "standard input" : file)} {text}\n"),
                await OfAsync(["apply", file, "--data-dir", _rig.Data], new MemoryStream(input ?? []))
            );
        }
    }

    /// <summary>The largest document arrives byte for byte, with the mark at its start and the ends of its lines.</summary>
    [Fact]
    public async Task The_document_is_sent_as_it_is_up_to_4_MB()
    {
        var document = new byte[4 * 1024 * 1024];
        Array.Fill(document, (byte)'#');
        byte[] start = [0xEF, 0xBB, 0xBF, .. "version: 1\r\n# \u0131\u011f\r\n"u8];
        start.CopyTo(document, 0);
        await using var server = await FalseServer.StartAsync(_rig, "{}");

        await OfAsync(["apply", "-", "--base", "41", "--data-dir", _rig.Data], new MemoryStream(document));

        var (what, body) = Assert.Single(server.Requests);
        Assert.Equal("POST /v1/apply?base=41", what);
        Assert.True(document.AsSpan().SequenceEqual(body), "Other bytes were sent.");
    }

    [Theory]
    [InlineData("apply")]
    [InlineData("rollback")]
    public async Task Without_a_server_that_can_be_reached_nothing_was_changed(string command)
    {
        _rig.Folder.Write("mapvolt.yaml", "version: 1\n");
        string[] start = command == "apply" ? ["apply", _rig.Folder.File("mapvolt.yaml")] : ["rollback", "40"];
        await SaysAsync(_rig.Data, AdminRig.NoServer(_rig.Data));

        var longer = _rig.Folder.File(new string('d', AdminRig.MostBytes));
        await SaysAsync(
            longer,
            $"mapvolt: No command can reach a server in the data directory {longer}: {AdminRig.TooLong(longer)}. {Untouched}\n"
        );

        _rig.Folder.Write("admin", "a file");
        await SaysAsync(
            _rig.Data,
            $"mapvolt: No command can reach a server in the data directory {_rig.Data}: 'admin' in the data directory is not the "
                + $"folder of a server. Remove it. {Untouched}\n"
        );
        File.Delete(_rig.Admin);
        if (!OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess)
        {
            await using var server = await FalseServer.StartAsync(_rig, "{}");
            File.SetUnixFileMode(_rig.Admin, UnixFileMode.None);
            try
            {
                await SaysAsync(
                    _rig.Data,
                    $"mapvolt: You have no right to open the folder 'admin' in the data directory {_rig.Data}. Run the command as "
                        + $"the user that runs the server. {Untouched}\n"
                );
            }
            finally
            {
                File.SetUnixFileMode(
                    _rig.Admin,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                );
            }
        }

        async Task SaysAsync(string data, string text) =>
            Assert.Equal((1, "", text), await OfAsync([.. start, "--data-dir", data]));
    }

    private const string Until = "Until then it takes no plan, apply or rollback.\n";
    private const string Unknown =
        "it is not known which revision is active in the data directory.\nDo not restart the server yet. Check the permissions and "
        + "the disk of the data directory, run mapvolt history, then choose the live revision with mapvolt rollback N.\n";

    [Theory]
    [InlineData(
        "41",
        "43",
        "Restart needed: the server serves revision 41, but revision 43 is active in the data directory.\n" + Until
    )]
    [InlineData(
        "null",
        "43",
        "Restart needed: the server serves no revision, but revision 43 is active in the data directory.\n" + Until
    )]
    [InlineData("41", "null", "The server serves revision 41, but " + Unknown)]
    [InlineData("null", "null", "The server serves no revision, but " + Unknown)]
    public async Task Status_says_first_that_another_revision_is_active(string served, string active, string text)
    {
        const string Ready = """
            { "state": "ready", "revision": 41, "stored": "2026-12-13T14:02:11Z", "content_of": null, "keys": null,
              "sources": [], "layers": [], "needs_restart": null }
            """;
        const string Unreadable = """
            { "state": "unreadable", "pointer": "damaged", "number": null, "reason": "It is damaged.", "needs_restart": null }
            """;
        var needs = $"\"needs_restart\": {{ \"served\": {served}, \"active\": {active} }}";

        var before = await StatusAsync(Ready);
        var after = await StatusAsync(Ready.Replace("\"needs_restart\": null", needs, StringComparison.Ordinal));

        Assert.StartsWith("Revision 41 is active", before, StringComparison.Ordinal);
        Assert.Equal(text + before, after);
        Assert.StartsWith("The file 'active' is damaged", await StatusAsync(Unreadable), StringComparison.Ordinal);
        // The advice of that state is old by now, so it is left out.
        Assert.Equal(
            text,
            await StatusAsync(Unreadable.Replace("\"needs_restart\": null", needs, StringComparison.Ordinal))
        );
        // Nothing is served yet: "no revision is active" would contradict it.
        var none = Ready
            .Replace("\"needs_restart\": null", needs, StringComparison.Ordinal)
            .Replace("\"revision\": 41", "\"revision\": 0", StringComparison.Ordinal);
        Assert.Contains("\"revision\": 0", none, StringComparison.Ordinal);
        Assert.Equal(text, await StatusAsync(none));

        async Task<string> StatusAsync(string answer)
        {
            await using var server = await FalseServer.StartAsync(_rig, answer);
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(0, await Cli.RunAsync(["status", "--data-dir", _rig.Data], output, error));
            Assert.Equal("", error.ToString());
            return output.ToString().Replace($" --data-dir {_rig.Data}", "", StringComparison.Ordinal);
        }
    }
}
