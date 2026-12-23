using System.Text.RegularExpressions;

namespace Mapvolt.Host.Tests;

/// <summary>
/// <c>mapvolt apply</c> and <c>mapvolt rollback</c> from the command line to a real server and back. Each command runs in
/// its own process.
/// </summary>
[Trait("Package", "Admin")]
public sealed class ApplyCommandTests : IDisposable
{
    private const string One = "version: 1\nserver: { title: One } # as it was\n";
    private const string Two = "version: 1\nserver: { title: Two }\n";
    private readonly AdminRig _rig = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _rig.Dispose();

    /// <summary>Types the line into a shell, which knows the folder only by what the line says.</summary>
    private Task<Ran> TypeAsync(string line) =>
        _rig.RunAsync(
            "/bin/sh",
            ["-c", $"cd \"$0\" && {line}", _rig.Folder.Path],
            new Dictionary<string, string>
            {
                ["PATH"] = $"{AppContext.BaseDirectory}:{Environment.GetEnvironmentVariable("PATH")}",
                ["MAPVOLT_DATA_DIR"] = "/nowhere",
            }
        );

    private async Task<string> DoneAsync(string line)
    {
        var ran = await TypeAsync(line);
        Assert.Equal((0, ""), (ran.Code, ran.Error));
        return ran.Text;
    }

    private static string LineOf(string text, string start) =>
        Assert.Single(text.Split('\n'), l => l.StartsWith(start, StringComparison.Ordinal))[start.Length..];

    /// <summary>The way of an operator who copies every line that is printed. A shell changes some signs in a name.</summary>
    [Theory]
    [InlineData("my data", "'my data'", "'my data.yaml'")]
    [InlineData("a'$HOME", @"'a'\''$HOME'", @"'a'\''$HOME.yaml'")]
    [InlineData("+,:=@%", "+,:=@%", "+,:=@%.yaml")]
    public async Task Every_printed_command_works_as_it_is_printed(string name, string shown, string shownFile)
    {
        _rig.Data = _rig.Folder.File(name);
        Directory.CreateDirectory(_rig.Data);
        _rig.Folder.Write("my maps.yaml", One);
        _rig.Folder.Write($"{name}.yaml", Two);
        await using var host = await _rig.ServeAsync(untilReady: false);
        var folder = $"--data-dir {shown}";

        var first = await DoneAsync($"mapvolt apply - {folder} < 'my maps.yaml'");
        Assert.EndsWith(
            "\n\nRevision 1 is active and maps are served from it. It is the first one, so there is no earlier one to go back "
                + "to.\n",
            first,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("lients", first, StringComparison.Ordinal);
        var plan = await DoneAsync($"mapvolt plan {shownFile} {folder}");
        Assert.Contains($"mapvolt apply {shownFile} ", plan, StringComparison.Ordinal);
        var second = await DoneAsync(LineOf(plan, "To activate: "));
        Assert.EndsWith(
            $"\nRevision 2 is active and maps are served from it.\nTo undo: mapvolt rollback 1 {folder}\n",
            second,
            StringComparison.Ordinal
        );
        // What plan has announced is what apply says that it did.
        Assert.Equal(
            plan[
                (plan.IndexOf("\n\n", StringComparison.Ordinal) + 2)..plan.IndexOf("Valid.", StringComparison.Ordinal)
            ],
            second[..second.IndexOf("Revision 2", StringComparison.Ordinal)]
        );
        var third = await DoneAsync(LineOf(second, "To undo: "));
        Assert.Contains(
            "\nRevision 3 is active and maps are served from it. It has the content of revision 1 and replaces revision 2.\n"
                + $"To undo: mapvolt rollback 2 {folder}\nNot taken back: ",
            third,
            StringComparison.Ordinal
        );
        Assert.Equal("", await DoneAsync(LineOf(third, "  mapvolt show ").Insert(0, "mapvolt show ")));
        Assert.Equal(One, await File.ReadAllTextAsync(_rig.Folder.File("mapvolt-3.yaml"), Ct));

        Assert.StartsWith(
            "Revision 3 is active",
            await DoneAsync($"mapvolt status {folder}"),
            StringComparison.Ordinal
        );
        Assert.Equal(
            "Nothing to do: revision 3 is active and has the same content as revision 1. No revision was stored.\n",
            await DoneAsync($"mapvolt rollback 1 {folder}")
        );
        Assert.Equal(
            "Nothing to apply: the active revision 3 says the same. Nothing was changed, and a changed comment is not stored "
                + "either.\n",
            await DoneAsync($"mapvolt apply mapvolt-3.yaml --base 3 {folder}")
        );
        var log = await host.StopAsync();
        Assert.Equal(3, Regex.Count(log, @"Revision \d is active\."));
    }

    [Fact]
    public async Task A_refusal_of_the_real_server_leaves_the_folder_as_it_was()
    {
        _rig.Folder.WriteRevision(1, null, One);
        _rig.Folder.Write("active", "1\n");
        _rig.Folder.Write("two.yaml", Two);
        _rig.Folder.Write("wrong.yaml", "version: 2\n");
        var file = _rig.Folder.File("two.yaml");
        await using var host = await _rig.ServeAsync();
        var files = _rig.Folder.Content();
        const string Not = "mapvolt: Not applied:";

        Assert.StartsWith($"{Not} revision 1 is active, so apply needs --base. ", await _rig.FailsAsync("apply", file));
        Assert.StartsWith(
            $"{Not} there is no revision 9. Revision 1 is active. ",
            await _rig.FailsAsync("apply", file, "--base", "9")
        );
        Assert.StartsWith(
            $"{Not} 1 error. Nothing was changed.\n{_rig.Folder.File("wrong.yaml")}:1:",
            await _rig.FailsAsync("apply", _rig.Folder.File("wrong.yaml"), "--base", "1")
        );
        Assert.Equal(
            "mapvolt: Not rolled back: there is no revision 9. List them with mapvolt history. Nothing was changed.\n",
            await _rig.FailsAsync("rollback", "9")
        );
        Assert.Equal(files, _rig.Folder.Content());
        // Whoever cuts the output off has changed the server all the same, and the exit code says so.
        var cut = await TypeAsync(
            $"{{ mapvolt apply two.yaml --base 1 --data-dir '{_rig.Data}'; echo \"code $?\" >&2; }} | true"
        );
        Assert.Equal("code 0\n", cut.Error);
        Assert.StartsWith("Revision 2 is active", await _rig.AnswerAsync("status"), StringComparison.Ordinal);
    }

    /// <summary>
    /// Nothing was sent yet, so there is nothing to say. The start of the document is longer than what a pipe holds: once it
    /// is written, the command reads and waits for the rest.
    /// </summary>
    [Theory]
    [InlineData("apply", "INT")]
    [InlineData("apply", "TERM")]
    [InlineData("plan", "INT")]
    [InlineData("plan", "TERM")]
    public async Task A_signal_before_anything_is_sent_ends_the_command_without_a_word(string command, string signal)
    {
        await using var server = await FalseServer.StartAsync(_rig, "{}");
        var program = Path.Combine(AppContext.BaseDirectory, "mapvolt");
        // A shell that starts a job in the background lets it ignore Ctrl+C, and the command would inherit that.
        using var work = _rig.Start(
            "/usr/bin/perl",
            ["-e", "$SIG{INT} = 'DEFAULT'; exec @ARGV", program, command, "-"]
        );
        try
        {
            var start = new byte[1024 * 1024];
            Array.Fill(start, (byte)'#');
            await work.StandardInput.BaseStream.WriteAsync(start, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct);

            await _rig.RunAsync("/bin/kill", [$"-{signal}", $"{work.Id}"]);
            await work.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

            Assert.NotEqual(0, work.ExitCode);
            Assert.Equal(
                "",
                await work.StandardOutput.ReadToEndAsync(Ct) + await work.StandardError.ReadToEndAsync(Ct)
            );
            Assert.Empty(server.Requests);
        }
        finally
        {
            work.Kill();
        }
    }

    /// <summary>Of two with the same base one wins. The other one is told, and what the winner sent is what is active.</summary>
    [Fact]
    public async Task Of_two_applies_at_once_exactly_one_is_active()
    {
        _rig.Folder.WriteRevision(1, null, One);
        _rig.Folder.Write("active", "1\n");
        await using var host = await _rig.ServeAsync();
        var losers = new List<string>();
        for (var number = 1; number <= 10; number++)
        {
            string[] texts =
            [
                $"version: 1\nserver: {{ title: a{number} }}\n",
                $"version: 1\nserver: {{ title: b{number} }}\n",
            ];
            _rig.Folder.Write("a.yaml", texts[0]);
            _rig.Folder.Write("b.yaml", texts[1]);

            var ran = await Task.WhenAll(
                new[] { "a.yaml", "b.yaml" }.Select(f =>
                    _rig.RunAsync("apply", _rig.Folder.File(f), "--base", $"{number}")
                )
            );

            var winner = Assert.Single(Enumerable.Range(0, 2), i => ran[i].Code == 0);
            Assert.Contains(
                $"\nRevision {number + 1} is active and maps are served from it.\nTo undo: mapvolt rollback {number}\n",
                ran[winner].Text,
                StringComparison.Ordinal
            );
            var other = ran[1 - winner];
            Assert.Equal((1, ""), (other.Code, other.Text));
            Assert.True(
                other.Error.StartsWith("mapvolt: Not applied: another plan, apply or rollback is running. ")
                    || other.Error.StartsWith(
                        $"mapvolt: Not applied: your plan compared with revision {number}, but revision {number + 1} is active now. "
                    ),
                other.Error
            );
            Assert.Contains("Nothing was changed.\n", other.Error, StringComparison.Ordinal);
            Assert.Equal(texts[winner], await _rig.AnswerAsync("show"));
            losers.Add(other.Error.Contains("another plan") ? "running" : "stale");
        }
        TestContext.Current.TestOutputHelper?.WriteLine(string.Join(' ', losers));
    }
}
