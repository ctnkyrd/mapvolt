using System.Text.RegularExpressions;
using Mapvolt.Config.Tests;
using Microsoft.AspNetCore.Http;

namespace Mapvolt.Host.Tests;

/// <content>Every refusal: nothing on standard output, and exit code 1, which is never 2.</content>
public sealed partial class ApplyTextTests
{
    private static readonly string[] _both = ["apply", "rollback"];

    private static string Not(string command) => command == "apply" ? "Not applied:" : "Not rolled back:";

    private static object Errors(params (int Line, int Column, string Message)[] errors) =>
        new
        {
            errors = errors.Select(e => new
            {
                line = e.Line,
                column = e.Column,
                message = e.Message,
            }),
        };

    [Fact]
    public async Task A_document_with_errors_names_each_with_its_place()
    {
        const string Then = "Correct the document, then run mapvolt plan.";
        var two = Answer("invalid", new { compared_with = 41 }, Errors((12, 3, "One."), (14, 1, "Two.")));
        var one = Answer("invalid", new { compared_with = 41 }, Errors((0, 0, "One.")));
        await RefusesAsync(
            "apply",
            $"Not applied: 2 errors. {Untouched}\nmapvolt.yaml:12:3: One.\nmapvolt.yaml:14:1: Two.\n{Then}",
            two
        );
        await RefusesAsync(
            "apply",
            $"Not applied: 2 errors. {Untouched}\nstandard input:12:3: One.\nstandard input:14:1: Two.\n{Then}",
            two,
            "-"
        );
        await RefusesAsync("apply", $"Not applied: 1 error. {Untouched}\nOne.\n{Then}", one);
        await RefusesAsync(
            "rollback",
            "Not rolled back: revision 40 no longer fits your database:\nrevision 40:12:3: One.\nTwo.\nRevision 41 is still active and maps are served "
                + "from it. Change the database, or get the document with mapvolt show 40 > old.yaml, edit it and apply it.",
            Answer("invalid", new { compared_with = 41, content_of = 40 }, Errors((12, 3, "One."), (0, 0, "Two.")))
        );
        await RefusesAsync(
            "rollback",
            "Not rolled back: Revision 40 has 2 errors, so this version cannot serve it.\nrevision 40:12:3: One.\nTwo.\nChoose another revision: mapvolt "
                + $"history. {Untouched}",
            Answer(
                "revision_unreadable",
                new
                {
                    compared_with = 41,
                    content_of = 40,
                    reason = "Revision 40 has 2 errors, so this version cannot serve it.",
                },
                Errors((12, 3, "One."), (0, 0, "Two."))
            )
        );
    }

    [Fact]
    public async Task A_source_that_is_silent_or_whose_password_is_written_down_is_named()
    {
        const string Silent = "Source city, layer wells: the database does not answer. Try again later.";
        object city = new { sources = new[] { "city" } };
        object two = new { sources = new[] { "city", "roads" } };
        foreach (var command in _both)
        {
            var not = Not(command);
            object why = new { reason = Silent };
            await RefusesAsync(command, $"{not} {Silent} {Untouched}", Answer("invalid", why));
            await RefusesAsync(
                command,
                $"{not} source city cannot be checked. {Silent} {Untouched}",
                Answer("invalid", why, city)
            );
            await RefusesAsync(
                command,
                $"{not} sources city, roads cannot be checked. {Silent} {Untouched}",
                Answer("invalid", why, two)
            );
        }
        object served = new { compared_with = 41, content_of = 40 };
        await RefusesAsync(
            "apply",
            "Not applied: the connection of source city has changed, and its database does not answer. What is known about its "
                + "tables may belong to another database. Try again when it answers, or put the old connection back. "
                + Untouched,
            Answer("invalid", new { compared_with = 41 }, city)
        );
        await RefusesAsync(
            "apply",
            "Not applied: the connections of sources city, roads have changed, and their databases do not answer. What is known "
                + "about their tables may belong to another database. Try again when they answer, or put the old connections "
                + $"back. {Untouched}",
            Answer("invalid", new { compared_with = 41 }, two)
        );
        await RefusesAsync(
            "rollback",
            "Not rolled back: source city of revision 40 uses another connection than the server uses now, and that database "
                + "does not answer. What is known about its tables may belong to another database. Try again when it answers. "
                + $"If you changed the file of the connection, you can also put the old connection back. {Untouched}",
            Answer("invalid", served, city)
        );
        await RefusesAsync(
            "rollback",
            "Not rolled back: sources city, roads of revision 40 use other connections than the server uses now, and those "
                + "databases do not answer. What is known about their tables may belong to another database. Try again when they "
                + "answer. If you changed the files of the connections, you can also put the old connections back. "
                + Untouched,
            Answer("invalid", served, two)
        );
        await RefusesAsync(
            "apply",
            "Not applied: line 12 of the document holds the password of source city. Stored revisions are never deleted, so "
                + "this document is not stored. Take the password out of that line. If the word stands there for another "
                + $"reason, the password is too easy to guess: change it in the database. {Untouched}",
            Answer("holds_password", new { compared_with = 41 }, city, Errors((12, 0, "")))
        );
    }

    [Fact]
    public async Task A_base_that_does_not_fit_says_what_is_active()
    {
        await RefusesAsync(
            "apply",
            "Not applied: revision 41 is active, so apply needs --base. Run mapvolt plan to see what your document changes: it prints "
                + $"the command. {Untouched}",
            Answer("no_base", new { compared_with = 41, revision = 41 })
        );
        const string Stale =
            $"Not applied: your plan compared with revision 41, but revision 43 is active now. {Untouched}\n";
        object active = new { compared_with = 43, revision = 43 };
        await BaseAsync(
            "41",
            $"{Stale}Changed since revision 41:\n  ~ parcels: another colour\nIf your document does not hold these changes, "
                + "applying it undoes them. Run mapvolt plan again, then apply.",
            Answer("stale_base", active, new { since_base = "  ~ parcels: another colour" })
        );
        await BaseAsync("41", $"{Stale}Run mapvolt plan again, then apply.", Answer("stale_base", active));
        await BaseAsync(
            "99",
            $"Not applied: there is no revision 99. Revision 43 is active. Run mapvolt plan again. {Untouched}",
            Answer("unknown_base", active)
        );
        await BaseAsync(
            "41",
            $"Not applied: --base 41 was given, but no revision is active. Run mapvolt plan again. {Untouched}",
            Answer("base_without_active")
        );

        async Task BaseAsync(string number, string text, string answer)
        {
            await using var server = await FalseServer.StartAsync(_rig, answer);
            Assert.Equal((1, "", $"mapvolt: {text}\n"), await RunAsync("apply", number: number));
            Assert.Equal($"POST /v1/apply?base={number}", Assert.Single(server.Requests).What);
        }
    }

    [Fact]
    public async Task A_refusal_of_both_commands_says_why_and_what_the_maps_show()
    {
        const string Choose = "mapvolt history, then mapvolt rollback N.";
        object served = new { compared_with = 41 };
        object asked = new { content_of = 40 };
        object full = new { reason = "the disk is full" };
        object denied = new { reason = "no permission" };
        const string Room = "Check free space and the permissions of the data directory, then run the command again.";
        const string Look =
            "Check the permissions and the disk of the data directory. The log of the server says more.";
        const string Moved =
            "the file 'active' changed while this command was running: something else writes to this data directory. This command "
            + "changed nothing. Stop the other writer, then run the command again.";
        const string Folder =
            $"'active' in the data directory is a folder. Remove it, then choose the live revision: {Choose}";
        const string Later =
            $"is active in the data directory. Restart the server, then run mapvolt status. {Untouched}";
        (string Answer, string Text)[] all =
        [
            (
                Answer("running"),
                $"{{not}} another plan, apply or rollback is running. Try again when it has ended. {Untouched}"
            ),
            (Answer("starting"), $"{{not}} the server is still starting. Try again in a moment. {Untouched}"),
            (
                Answer("stopping"),
                $"{{not}} the server is stopping. Run the command again when it has started. {Untouched}"
            ),
            (
                Answer("not_settled", served),
                "{not} the server is still finishing work of an earlier revision or command. Try again in a few minutes. "
                    + Untouched
            ),
            (
                Answer("too_slow", served),
                "{not} checking the document took longer than 2 minutes, a fixed limit. Try again when the database is less "
                    + $"busy. {Untouched}"
            ),
            (Answer("pointer_is_folder", served), $"{{not}} {Folder} {Untouched}{NoRestart}"),
            (Answer("pointer_is_folder"), $"{{not}} {Folder} {Untouched}{NoLayers}"),
            (
                Answer("needs_restart", served, new { revision = 43 }),
                $"{{not}} the server serves revision 41, but revision 43 {Later}"
            ),
            (
                Answer("needs_restart", new { revision = 43 }),
                $"{{not}} the server serves no revision, but revision 43 {Later}"
            ),
            (
                Answer("store_unreadable", served, denied),
                $"{{not}} 'active' cannot be read: no permission. {Look} {Untouched}{NoRestart}"
            ),
            (
                Answer("store_unreadable", served, new { revision = 41, reason = "the disk gave an error" }),
                $"{{not}} the active revision 41 cannot be read: the disk gave an error. {Look} {Untouched}{NoRestart}"
            ),
            (
                Answer("store_unreadable", denied),
                $"{{not}} 'active' cannot be read: no permission. {Look} {Untouched}{NoLayers}"
            ),
            (
                Answer("not_stored", served, full),
                $"{{not}} the revision could not be stored: the disk is full. {Room} The active revision was not changed.{Still}"
            ),
            (
                Answer("not_stored", denied),
                $"{{not}} the revision could not be stored: no permission. {Room} The active revision was not changed.{NoLayers}"
            ),
            (
                Answer("not_activated", served, full, new { revision = 42 }),
                "Not activated: revision 42 is stored, but could not be made active: the disk is full. "
                    + $"{Room} The active revision was not changed.{Still}"
            ),
            (
                Answer("two_writers", served, new { revision = 42, active_now = 43 }),
                "Check now: revision 43 is active, not your new revision 42. Something else writes to this data directory, for "
                    + $"example a second server: stop it, then restart this server.{Still}"
            ),
            (
                Answer("two_writers", served, new { revision = 42 }),
                "Check now: it is not known which revision is active. Do not restart the server yet. Check the permissions and "
                    + $"the disk of the data directory, then run mapvolt history.{Still}"
            ),
            (Answer("active_moved", served), $"{{not}} {Moved}{Still}"),
            (Answer("active_moved"), $"{{not}} {Moved}{NoLayers}"),
            (
                Answer("not_switched", served, new { revision = 42 }),
                "Revision 42 is active in the data directory, but the running server still serves revision 41. Restart the "
                    + "server: it then serves revision 42, and you need not repeat the command.\nTo go back after the restart: "
                    + "mapvolt rollback 41"
            ),
            (
                Answer("not_switched", new { revision = 42 }),
                "Revision 42 is active in the data directory, but the running server still serves no layers. Restart the server: "
                    + "it then serves revision 42, and you need not repeat the command."
            ),
        ];
        foreach (var command in _both)
        {
            foreach (var (answer, text) in all)
            {
                await RefusesAsync(command, text.Replace("{not}", Not(command), StringComparison.Ordinal), answer);
            }
        }

        const string Damaged =
            "the file 'active' is damaged or missing, so it is not known which revision is live. Choose the one that should be "
            + $"live: run {Choose} {Untouched}";
        await RefusesAsync("apply", $"Not applied: {Damaged}{NoRestart}", Answer("pointer_damaged", served));
        await RefusesAsync("apply", $"Not applied: {Damaged}{NoLayers}", Answer("pointer_damaged"));
        const string Errors =
            "Revision 43 has 1 error, so this version cannot serve it. Do not restart the server: it would then serve no layers.";
        await RefusesAsync(
            "apply",
            $"Not applied: the active revision 43 cannot be read: {Errors} Go back to an earlier one: run {Choose} "
                + Untouched
                + Still,
            Answer("active_unreadable", served, new { revision = 43, reason = Errors })
        );
        await RefusesAsync(
            "rollback",
            $"Not rolled back: revision 40 cannot be read: no permission. {Look} {Untouched}{Still}",
            Answer("store_unreadable", served, asked, denied)
        );
        await RefusesAsync(
            "rollback",
            $"Not rolled back: revision 40 cannot be read: Its facts are damaged. Choose another one (mapvolt history), or "
                + $"restore the file from a backup. {Untouched}",
            Answer("revision_unreadable", served, asked, new { reason = "Its facts are damaged." })
        );
        await using var server = await FalseServer.StartAsync(_rig, Answer("not_found", served));
        Assert.Equal(
            (
                1,
                "",
                $"mapvolt: Not rolled back: there is no revision 99. List them with mapvolt history. {Untouched}\n"
            ),
            await RunAsync("rollback", number: "99")
        );
    }

    private const string NotSure =
        "The change may or may not be active. Run mapvolt status before you do anything else.";
    private const string Gone =
        $"mapvolt: The connection to the server ended, or it took too long to answer. {NotSure}\n";

    /// <summary>Unlike a plan, the change may have been made. No text here says that nothing was changed.</summary>
    [Theory]
    [InlineData("apply")]
    [InlineData("rollback")]
    public async Task An_answer_that_does_not_come_or_is_none_never_says_that_nothing_changed(string command)
    {
        const string Form =
            "The answer of the server is too large or cannot be read. Nothing was printed. Run mapvolt status to see what is active.";
        const string Defect =
            $"The server could not do this because of an error in Mapvolt. Its log says more. Run mapvolt status before you do anything else.";
        var older =
            $"The running server is version 0.0.1 and this command is version {MapvoltHost.Version}. Restart the server with "
            + $"version {MapvoltHost.Version}. Run mapvolt status to see what is active.";
        (string Body, int Code, string? Version, string Text)[] all =
        [
            ("""{"error":"x"}""", 404, "0.0.1", older),
            (Answer("later"), 200, "0.0.1", older),
            (Answer("later"), 200, null, Form),
            (Answer("valid"), 200, null, Form),
            (Answer("active"), 200, null, Form),
            (Answer("invalid"), 200, null, Form),
            ("""{"outcome":"active"}""", 200, null, Form),
            ("", 200, null, Form),
            (new string(' ', (16 * 1024 * 1024) + 1), 200, null, Form),
            ("""{"error":"x"}""", 400, null, Defect),
            ("""{"error":"x"}""", 500, null, Defect),
            (
                """{"error":"x"}""",
                503,
                null,
                $"Another command is running on this server. Try again in a moment. {Untouched}"
            ),
        ];
        foreach (var (body, code, version, text) in all)
        {
            await using var server = await FalseServer.StartAsync(_rig, body, code, version);
            Assert.Equal((1, "", $"mapvolt: {text}\n"), await RunAsync(command));
        }

        await using (await FalseServer.StartAsync(_rig, c => Task.Run(c.Abort)))
        {
            Assert.Equal((1, "", Gone), await RunAsync(command));
        }
        var clock = new ManualClock();
        var asked = new TaskCompletionSource();
        await using var silent = await FalseServer.StartAsync(_rig, context =>
        {
            asked.SetResult();
            return Task.Delay(Timeout.Infinite, context.RequestAborted);
        });
        var waits = RunAsync(command, clock: clock);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        clock.Advance(TimeSpan.FromSeconds(149.9));
        await SilentRig.SettleAsync();
        Assert.False(waits.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(0.1));
        Assert.Equal((1, "", Gone), await waits.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    /// <summary>Exit code 0 stands for a change that was made, so a broken answer may never have it.</summary>
    [Fact]
    public async Task A_changed_answer_is_printed_safely_or_refused()
    {
        const string Bad = "a\u001b[2J\u202e\rb";
        object bad = new
        {
            reason = Bad,
            sources = new[] { Bad },
            new_connections = new[] { Bad },
        };
        string[] all =
        [
            Applied(new { changes = Bad }, Errors((1, 1, Bad)), bad),
            RolledBack(new { losses = Bad, held_passwords = new[] { new { line = 1, source = Bad } } }),
            Answer(
                "same",
                new
                {
                    compared_with = 41,
                    revision = 41,
                    content_of = 41,
                },
                bad
            ),
            Answer("invalid", new { compared_with = 41 }, Errors((1, 1, Bad))),
            Answer(
                "stale_base",
                new
                {
                    compared_with = 43,
                    revision = 43,
                    since_base = Bad,
                }
            ),
            Answer("not_stored", new { compared_with = 41 }, bad),
        ];
        string[] parts = ["null", "-1", "{", "]", "\\u001b", "1e999", "\"", "\u001b", ",", "99999999999999999999"];
        var random = new Random(4142);
        var body = "";
        await using var server = await FalseServer.StartAsync(_rig, context => context.Response.WriteAsync(body));
        for (var i = 0; i < 600; i++)
        {
            body = all[i % all.Length];
            if (i >= all.Length * 2)
            {
                var at = random.Next(body.Length);
                body = random.Next(3) switch
                {
                    0 => body.Remove(at, Math.Min(random.Next(1, 20), body.Length - at)),
                    1 => body.Insert(at, parts[random.Next(parts.Length)]),
                    _ => body[..at],
                };
            }

            var (code, output, error) = await RunAsync(i / all.Length % 2 == 0 ? "apply" : "rollback", number: "41");

            Assert.True(
                code == 0
                    ? error == "" && (body.Contains("\"active\"") || body.Contains("\"same\""))
                    : code == 1 && output == "" && error.StartsWith("mapvolt: "),
                $"{i}: {code} {error} {body}"
            );
            Assert.False(Control().IsMatch(output + error), $"{i}: {output}{error}");
        }
    }

    [GeneratedRegex(@"[\p{Cc}\p{Cf}-[\n]]")]
    private static partial Regex Control();
}
