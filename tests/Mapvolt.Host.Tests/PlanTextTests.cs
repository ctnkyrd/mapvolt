using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Mapvolt.Host.Tests;

/// <summary>
/// What <c>mapvolt plan</c> prints for each answer of a server, word for word, on which stream and with which exit code.
/// The server is a false one, so that every answer can be given.
/// </summary>
[Trait("Package", "Admin")]
public sealed partial class PlanTextTests : IDisposable
{
    private const string Untouched = "Nothing was changed.";
    private const string Checked = "Tables, columns and styles were checked. No map was drawn.\n";
    private const string Changes = "Changes:\n  ~ parcels: another colour";
    private const string Losses = "Clients lose:\n  layer \"stops\"";

    /// <summary>The names of the real server. The tests of the command ask that one.</summary>
    private static readonly JsonSerializerOptions _names = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private readonly AdminRig _rig = new();

    public PlanTextTests() => _rig.Folder.Write("mapvolt.yaml", "version: 1\n");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _rig.Dispose();

    /// <summary>Listens in the place of the server, and keeps what it was sent.</summary>
    private sealed class FalseServer(WebApplication app, string place) : IAsyncDisposable
    {
        public List<(string What, byte[] Body)> Requests { get; } = [];

        public static async Task<FalseServer> StartAsync(AdminRig rig, Func<HttpContext, Task> answer)
        {
            Directory.CreateDirectory(rig.Admin);
            var builder = WebApplication.CreateEmptyBuilder(new());
            builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.ListenUnixSocket(rig.Socket));
            var app = builder.Build();
            var server = new FalseServer(app, rig.Admin);
            app.Run(async context =>
            {
                using var body = new MemoryStream();
                await context.Request.Body.CopyToAsync(body);
                server.Requests.Add(($"{context.Request.Method} {context.Request.Path}", body.ToArray()));
                await answer(context);
            });
            await app.StartAsync(Ct);
            return server;
        }

        public static Task<FalseServer> StartAsync(AdminRig rig, string body, int code = 200, string? version = null) =>
            StartAsync(rig, context =>
            {
                context.Response.StatusCode = code;
                context.Response.Headers["Mapvolt-Version"] = version ?? MapvoltHost.Version;
                return context.Response.WriteAsync(body);
            });

        public async ValueTask DisposeAsync()
        {
            using var now = new CancellationTokenSource(0);
            await app.StopAsync(now.Token);
            await app.DisposeAsync();
            Directory.Delete(place, recursive: true);
        }
    }

    /// <summary>
    /// Runs the command in this process. The two paths of this test are taken out of what it printed, which are as the user
    /// gave them: what is left is the text of the specification.
    /// </summary>
    private async Task<(int Code, string Output, string Error)> PlanAsync(
        string document = "mapvolt.yaml",
        Stream? input = null,
        TimeProvider? clock = null
    )
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var file = document == "-" ? "-" : _rig.Folder.File(document);
        var code = await Cli.RunAsync(["plan", file, "--data-dir", _rig.Data], output, error, null, input, clock);
        return (code, Plain(output), Plain(error));

        string Plain(StringWriter text) =>
            text.ToString()
                .Replace($" --data-dir {_rig.Data}", "", StringComparison.Ordinal)
                .Replace(_rig.Folder.Path + "/", "", StringComparison.Ordinal);
    }

    private Task<(int Code, string Output, string Error)> OfAsync(ChangeAnswer answer, string document) =>
        OfAsync(JsonSerializer.Serialize(answer, _names), document);

    private async Task<(int Code, string Output, string Error)> OfAsync(string answer, string document)
    {
        await using var server = await FalseServer.StartAsync(_rig, answer);
        var ran = await PlanAsync(document, new MemoryStream("version: 1\n"u8.ToArray()));
        Assert.Equal("POST /v1/plan", Assert.Single(server.Requests).What); // nothing is asked twice
        return ran;
    }

    private async Task PrintsAsync(int code, string text, ChangeAnswer answer, string document = "mapvolt.yaml") =>
        Assert.Equal((code, text, ""), await OfAsync(answer, document));

    private async Task RefusesAsync(string text, ChangeAnswer answer, string document = "mapvolt.yaml") =>
        Assert.Equal((1, "", $"mapvolt: {text}\n"), await OfAsync(answer, document));

    private static ChangeAnswer Valid(long? with = 41) =>
        new(ChangeOutcome.Valid, with, Changes: Changes, Losses: with is null ? null : Losses);

    private static ChangeAnswer Same() =>
        new(ChangeOutcome.Same, 41, Changes: "No change. The documents say the same.", Losses: null);

    [Fact]
    public async Task A_valid_document_is_compared_and_the_next_command_is_printed()
    {
        const string Compared = $"Compared with revision 41 (active).\n\n{Changes}\n\n{Losses}\n\n";
        const string ValidNow = "Valid. Nothing has changed yet.\n";
        await PrintsAsync(
            0,
            $"{Compared}{ValidNow}{Checked}To activate: mapvolt apply mapvolt.yaml --base 41\n",
            Valid()
        );
        await PrintsAsync(
            0,
            $"{Compared}{ValidNow}{Checked}To activate, run the same command with apply in place of plan, and add --base 41.\n",
            Valid(),
            "-"
        );
        const string First =
            $"Compared with no revision: none is active yet.\n\n{Changes}\n\n{ValidNow}{Checked}To activate";
        await PrintsAsync(0, $"{First}: mapvolt apply mapvolt.yaml\n", Valid(with: null));
        await PrintsAsync(0, $"{First}, run the same command with apply in place of plan.\n", Valid(with: null), "-");
    }

    [Fact]
    public async Task Warnings_stand_before_the_verdict_with_their_place_and_the_exit_code_is_2()
    {
        const string Compared = $"Compared with revision 41 (active).\n\n{Changes}\n\n{Losses}\n\nWarnings:\n";
        const string Apply = "To activate: mapvolt apply mapvolt.yaml --base 41\n";
        var one = Valid() with { Warnings = [new(2, 5, "This system is not offered.")] };
        await PrintsAsync(
            2,
            $"{Compared}mapvolt.yaml:2:5: This system is not offered.\nValid, 1 warning. Nothing has changed yet.\n{Checked}{Apply}",
            one
        );
        await PrintsAsync(
            2,
            $"{Compared}mapvolt.yaml:2:5: This system is not offered.\nlayers.a: No index.\nValid, 2 warnings. Nothing "
                + "has changed yet.\nNo map was drawn. The tables of source city were not checked, because it does not "
                + $"answer.\n{Apply}",
            one with
            {
                Warnings = [.. one.Warnings, new(0, 0, "layers.a: No index.")],
                Sources = ["city"],
            }
        );
        await PrintsAsync(
            0,
            $"Compared with revision 41 (active).\n\n{Changes}\n\n{Losses}\n\nValid. Nothing has changed yet.\nNo map was "
                + "drawn. The tables of sources city, roads were not checked, because they do not answer.\n"
                + Apply,
            Valid() with
            {
                Sources = ["city", "roads"],
            }
        );
    }

    [Fact]
    public async Task A_document_that_says_the_same_needs_no_next_command()
    {
        const string Compared = "No change. The documents say the same.\n";
        await PrintsAsync(0, $"{Compared}Valid. Nothing to apply.\n{Checked}", Same());
        await PrintsAsync(
            0,
            $"{Compared}Valid. Nothing to apply.\n{Moved("city")}{Moved("roads")}{Checked}",
            Same() with
            {
                NewConnections = ["city", "roads"],
            }
        );
        // Nothing changes with it, so its warnings are not news, and the exit code is not 2.
        await PrintsAsync(
            0,
            $"{Compared}Warnings:\nlayers.a: No index.\nValid, 1 warning. Nothing to apply.\n{Checked}",
            Same() with
            {
                Warnings = [new(0, 0, "layers.a: No index.")],
            }
        );
        const string Lost = $"{Compared}\nThe document is the same, but the tables have changed.\n{Losses}\n\n";
        await PrintsAsync(0, $"{Lost}Valid. Nothing to apply.\n{Checked}", Same() with { Losses = Losses });
        await PrintsAsync(
            0,
            $"{Lost}Warnings:\nlayers.a: No index.\nValid, 1 warning. Nothing to apply.\n{Moved("city")}{Checked}",
            Same() with
            {
                Losses = Losses,
                Warnings = [new(0, 0, "layers.a: No index.")],
                NewConnections = ["city"],
            }
        );

        static string Moved(string source) =>
            $"The file with the connection of source {source} has changed. The server still uses the old connection. The new "
            + "one was checked: restart the server to use it.\n";
    }

    [Fact]
    public async Task Errors_of_the_document_are_counted_and_have_their_place()
    {
        var two = new ChangeAnswer(ChangeOutcome.Invalid, 41) { Errors = [new(12, 3, "One."), new(14, 1, "Two.")] };
        await RefusesAsync($"Not valid: 2 errors. {Untouched}\nmapvolt.yaml:12:3: One.\nmapvolt.yaml:14:1: Two.", two);
        await RefusesAsync(
            $"Not valid: 1 error. {Untouched}\nmapvolt.yaml:12:3: One.",
            two with
            {
                Errors = [two.Errors[0]],
            }
        );
        await RefusesAsync($"Not valid: 1 error. {Untouched}\nOne.", two with { Errors = [new(0, 0, "One.")] });
        await RefusesAsync(
            $"Not valid: 2 errors. {Untouched}\nstandard input:12:3: One.\nstandard input:14:1: Two.",
            two,
            "-"
        );
    }

    [Fact]
    public async Task Every_other_refusal_says_why_and_what_to_do()
    {
        const string Silent = "Source city, layer wells: the database does not answer. Try again later.";
        (ChangeAnswer Answer, string Text)[] all =
        [
            (
                new(ChangeOutcome.Invalid, Reason: Silent) { Sources = ["city"] },
                $"source city cannot be checked. {Silent}"
            ),
            (
                new(ChangeOutcome.Invalid, Reason: Silent) { Sources = ["city", "roads"] },
                $"sources city, roads cannot be checked. {Silent}"
            ),
            (new(ChangeOutcome.Invalid, Reason: Silent), Silent),
            (
                new(ChangeOutcome.Invalid, 41) { Sources = ["city", "roads"] },
                "the connections of sources city, roads have changed, and their databases do not answer. What is known about "
                    + "their tables may belong to another database. Try again when they answer, or put the old connections "
                    + "back."
            ),
            (
                new(ChangeOutcome.Invalid, 41) { Sources = ["city"] },
                "the connection of source city has changed, and its database does not answer. What is known about its tables "
                    + "may belong to another database. Try again when it answers, or put the old connection back."
            ),
            (new(ChangeOutcome.Running), "another plan, apply or rollback is running. Try again when it has ended."),
            (new(ChangeOutcome.Starting), "the server is still starting. Try again in a moment."),
            (new(ChangeOutcome.Stopping), "the server is stopping. Run the command again when it has started."),
            (
                new(ChangeOutcome.NotSettled, 41),
                "the server is still finishing work of an earlier revision or command. Try again in a few minutes."
            ),
            (
                new(ChangeOutcome.TooSlow, 41),
                "checking the document took longer than 2 minutes, a fixed limit. Try again when the database is less busy."
            ),
            (
                new(ChangeOutcome.PointerDamaged, 41),
                "the file 'active' is damaged or missing, so it is not known which revision is live. Choose the one that "
                    + "should be live: run mapvolt history, then mapvolt rollback N."
            ),
            (
                new(ChangeOutcome.PointerIsFolder, 41),
                "'active' in the data directory is a folder. Remove it, then choose the live revision: mapvolt history, then "
                    + "mapvolt rollback N."
            ),
            (
                new(ChangeOutcome.ActiveUnreadable, 40, 41, Reason: "It is damaged."),
                "the active revision 41 cannot be read: It is damaged. Go back to an earlier one: run mapvolt history, then "
                    + "mapvolt rollback N."
            ),
            (
                new(ChangeOutcome.NeedsRestart, 41, 43),
                "the server serves revision 41, but revision 43 is active in the data directory. Restart the server, then run "
                    + "mapvolt status."
            ),
            (
                new(ChangeOutcome.NeedsRestart, null, 43),
                "the server serves no revision, but revision 43 is active in the data directory. Restart the server, then run "
                    + "mapvolt status."
            ),
        ];
        foreach (var (answer, text) in all)
        {
            await RefusesAsync($"Not compared: {text} {Untouched}", answer);
        }
        await RefusesAsync(
            "Not valid: line 12 of the document holds the password of source city. Stored revisions are never deleted, so this "
                + "document is not stored. Take the password out of that line. If the word stands there for another reason, "
                + $"the password is too easy to guess: change it in the database. {Untouched}",
            new(ChangeOutcome.HoldsPassword, 41) { Errors = [new(12, 0, "")], Sources = ["city"] }
        );
    }

    /// <summary>Another revision would not help here, so none is offered.</summary>
    [Theory]
    [InlineData(null, "no permission", "'active'")]
    [InlineData(41, "no permission", "the active revision 41")]
    [InlineData(41, "the disk gave an error", "the active revision 41")]
    public async Task A_folder_that_cannot_be_read_is_told_from_a_damaged_revision(int? active, string why, string what)
    {
        var answer = JsonSerializer
            .Serialize(new ChangeAnswer(ChangeOutcome.ActiveUnreadable, 41, active, Reason: why), _names)
            .Replace("active_unreadable", "store_unreadable", StringComparison.Ordinal);

        Assert.Equal(
            (
                1,
                "",
                $"mapvolt: Not compared: {what} cannot be read: {why}. Check the permissions and the disk of the data "
                    + $"directory. The log of the server says more. {Untouched}\n"
            ),
            await OfAsync(answer, "mapvolt.yaml")
        );
    }

    [Theory]
    [InlineData("""{"outcome":"later"}""", 200, "0.0.1", "older")]
    [InlineData("""{"outcome":"valid"}""", 200, "0.0.1", "older")]
    [InlineData("""{"error":"x"}""", 404, "0.0.1", "older")]
    [InlineData("""{"error":"x"}""", 404, null, "defect")]
    [InlineData("""{"error":"x"}""", 413, null, "defect")]
    [InlineData("""{"error":"x"}""", 500, null, "defect")]
    [InlineData("", 200, null, "form")]
    [InlineData("null", 200, null, "form")]
    [InlineData("[]", 200, null, "form")]
    [InlineData("{}", 200, null, "form")]
    [InlineData("""{"outcome":1}""", 200, null, "form")]
    [InlineData("""{"outcome":"valid"}""", 200, null, "form")]
    [InlineData("""{"outcome":"invalid"}""", 200, null, "form")]
    [InlineData("large", 200, null, "form")]
    public async Task An_answer_that_is_none_is_refused_whole(string body, int code, string? version, string text)
    {
        body = body == "large" ? new string(' ', 16 * 1024 * 1024 + 1) : body;
        await using var server = await FalseServer.StartAsync(_rig, body, code, version);

        var ran = await PlanAsync();

        var error = text switch
        {
            "older" =>
                $"The running server is version 0.0.1 and this command is version {MapvoltHost.Version}. Restart the server "
                    + $"with version {MapvoltHost.Version}. Run mapvolt status to see what is active.",
            "defect" =>
                "The server could not do this because of an error in Mapvolt. Its log says more. Run mapvolt status before you "
                    + "do anything else.",
            _ =>
                "The answer of the server is too large or cannot be read. Nothing was printed. Run mapvolt status to see what "
                    + "is active.",
        };
        Assert.Equal((1, "", $"mapvolt: {error}\n"), ran);
    }

    /// <summary>The server itself gives up after 120 s, so the client waits for that answer: 150 s, and not longer.</summary>
    [Fact]
    public async Task A_server_that_says_nothing_is_left_after_150_seconds()
    {
        var clock = new ManualClock();
        var asked = new TaskCompletionSource();
        await using var server = await FalseServer.StartAsync(_rig, context =>
        {
            asked.SetResult();
            return Task.Delay(Timeout.Infinite, context.RequestAborted);
        });

        var plan = PlanAsync(clock: clock);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        clock.Advance(TimeSpan.FromSeconds(149.9));
        await SilentRig.SettleAsync();
        Assert.False(plan.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(0.1));

        Assert.Equal((1, "", AdminClientTests.Ended), await plan.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task A_connection_that_ends_without_an_answer_is_named()
    {
        await using var server = await FalseServer.StartAsync(_rig, context =>
        {
            context.Abort();
            return Task.CompletedTask;
        });

        Assert.Equal((1, "", AdminClientTests.Ended), await PlanAsync());
        Assert.Single(server.Requests);
    }

    /// <summary>The largest document arrives as it is, byte for byte, with the mark at its start and the ends of its lines.</summary>
    [Fact]
    public async Task The_document_is_sent_as_it_is_up_to_4_MB()
    {
        var document = new byte[4 * 1024 * 1024];
        Array.Fill(document, (byte)'#');
        byte[] start = [0xEF, 0xBB, 0xBF, .. "version: 1\r\n# \u0131\u011f\r\n"u8];
        start.CopyTo(document, 0);
        _rig.Folder.Write("large.yaml", document);
        await using var server = await FalseServer.StartAsync(_rig, JsonSerializer.Serialize(Same(), _names));

        Assert.Equal(0, (await PlanAsync("large.yaml")).Code);
        Assert.Equal(0, (await PlanAsync("-", new MemoryStream(document))).Code);

        Assert.Equal(2, server.Requests.Count);
        Assert.All(server.Requests, r =>
            Assert.True(document.AsSpan().SequenceEqual(r.Body), "Other bytes were sent.")
        );
    }

    /// <summary>Whatever cannot be a document is refused here, before anything is sent.</summary>
    [Fact]
    public async Task A_document_that_cannot_be_read_is_never_sent()
    {
        const string Large = $"is larger than 4 MB, the most a document may have. {Untouched}";
        const string NotText = $"is not UTF-8 text. Save it as UTF-8. {Untouched}";
        await using var server = await FalseServer.StartAsync(_rig, JsonSerializer.Serialize(Same(), _names));
        var large = new byte[4 * 1024 * 1024 + 1];
        Array.Fill(large, (byte)'#');
        byte[] latin = [.. "version: 1 # "u8, 0xFC];
        _rig.Folder.Write("large.yaml", large);
        _rig.Folder.Write("latin.yaml", latin);
        _rig.Folder.Write("wide.yaml", [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("version: 1\n")]);
        Directory.CreateDirectory(_rig.Folder.File("folder"));

        await SaysAsync("large.yaml", $"large.yaml {Large}");
        await SaysAsync("latin.yaml", $"latin.yaml {NotText}");
        await SaysAsync("wide.yaml", $"wide.yaml {NotText}");
        await SaysAsync("-", $"standard input {Large}", large);
        await SaysAsync("-", $"standard input {NotText}", latin);
        await SaysAsync("missing.yaml", "missing.yaml cannot be read: it does not exist.");
        await SaysAsync("no/mapvolt.yaml", "no/mapvolt.yaml cannot be read: it does not exist.");
        await SaysAsync("folder", "folder cannot be read: it is a folder.");
        if (!Environment.IsPrivilegedProcess)
        {
            _rig.Folder.SetReadable("mapvolt.yaml", false);
            await SaysAsync("mapvolt.yaml", "mapvolt.yaml cannot be read: no permission.");
        }
        Assert.Empty(server.Requests);

        async Task SaysAsync(string document, string text, byte[]? input = null) =>
            Assert.Equal(
                (1, "", $"mapvolt: Not compared: {text}\n"),
                await PlanAsync(document, new MemoryStream(input ?? []))
            );
    }

    /// <summary>A terminal obeys some signs. None reaches it, from no field and not from the name of the file.</summary>
    [Fact]
    public async Task Signs_that_nobody_sees_are_printed_as_numbers()
    {
        const string Bad = "a\u001b[2J\u202e\rb";
        const string Shown = @"a\u001B[2J\u202E\u000Db";
        ErrorLine[] lines = [new(1, 1, Bad + "\nc")];
        ChangeAnswer[] all =
        [
            new(ChangeOutcome.Valid, 41, Changes: Bad, Losses: Bad) { Warnings = [.. lines], Sources = [Bad] },
            new(ChangeOutcome.Same, 41, Changes: Bad) { NewConnections = [Bad] },
            new(ChangeOutcome.Invalid, 41) { Errors = [.. lines] },
            new(ChangeOutcome.Invalid, Reason: Bad),
            new(ChangeOutcome.Invalid, 41) { Sources = [Bad] },
            new(ChangeOutcome.HoldsPassword, 41) { Errors = [new(1, 0, "")], Sources = [Bad] },
            new(ChangeOutcome.ActiveUnreadable, 41, 41, Reason: Bad),
        ];
        _rig.Folder.Write(Bad, "version: 1\n");
        foreach (var answer in all)
        {
            var (_, output, error) = await OfAsync(answer, Bad);

            Assert.Contains(Shown, output + error, StringComparison.Ordinal);
            Assert.False(Control().IsMatch(output + error), $"{answer.Outcome}: {output}{error}");
        }
        var (_, _, one) = await OfAsync(all[2], "mapvolt.yaml");
        Assert.EndsWith($"mapvolt.yaml:1:1: {Shown}\\u000Ac\n", one, StringComparison.Ordinal); // an error is one line
    }

    [Fact]
    public async Task A_changed_answer_is_printed_safely_or_refused()
    {
        var random = new Random(7207);
        string[] parts = ["null", "-1", "{", "]", "\\u001b", "1e999", "\"", "\u001b", ",", "99999999999999999999"];
        ChangeAnswer[] all =
        [
            Valid() with
            {
                Warnings = [new(2, 5, "One."), new(0, 0, "Two.")],
                Sources = ["city"],
            },
            Same() with
            {
                NewConnections = ["city"],
            },
            new(ChangeOutcome.Invalid, 41) { Errors = [new(2, 5, "One.")] },
            new(ChangeOutcome.HoldsPassword, 41) { Errors = [new(12, 0, "")], Sources = ["city"] },
        ];
        var body = "";
        await using var server = await FalseServer.StartAsync(_rig, context => context.Response.WriteAsync(body));
        for (var i = 0; i < 400; i++)
        {
            body = JsonSerializer.Serialize(all[i % all.Length], _names);
            var at = random.Next(body.Length);
            body = random.Next(3) switch
            {
                0 => body.Remove(at, Math.Min(random.Next(1, 20), body.Length - at)),
                1 => body.Insert(at, parts[random.Next(parts.Length)]),
                _ => body[..at],
            };

            var (code, output, error) = await PlanAsync();

            Assert.True(
                code is 0 or 2 ? error == "" : code == 1 && output == "" && error.StartsWith("mapvolt: "),
                $"{i}: {code} {error} {body}"
            );
            Assert.False(Control().IsMatch(output + error), $"{i}: {output}{error}");
        }
    }

    [GeneratedRegex(@"[\p{Cc}\p{Cf}-[\n]]")]
    private static partial Regex Control();
}
