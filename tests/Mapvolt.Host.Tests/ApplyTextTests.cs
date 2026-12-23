using System.Text.Json;
using System.Text.Json.Nodes;
using Mapvolt.Config.Tests;

namespace Mapvolt.Host.Tests;

/// <summary>
/// What <c>mapvolt apply</c> and <c>mapvolt rollback</c> print for each answer of a server, word for word, on which stream
/// and with which exit code. The server is a false one, so that every answer can be given. It serves revision 41 (served),
/// 42 is the new one, 43 another one and 40 the one that a rollback asks for.
/// </summary>
[Trait("Package", "Admin")]
public sealed partial class ApplyTextTests : IDisposable
{
    private const string Untouched = "Nothing was changed.";
    private const string Changes = "Changes:\n  ~ parcels: another colour";
    private const string Losses = "Clients lose:\n  layer \"stops\"";
    private const string Still = "\nMaps are still served from revision 41.";
    private const string NoRestart = $"{Still} Do not restart the server before this is fixed.";
    private const string NoLayers = "\nThe server serves no layers.";
    private const string Active = "Revision 42 is active and maps are served from it.\n";
    private const string Undo = "To undo: mapvolt rollback 41\n";
    private const string Compared = $"{Changes}\n\n{Losses}\n\n";

    private readonly AdminRig _rig = new();

    public ApplyTextTests() => _rig.Folder.Write("mapvolt.yaml", "version: 1\n");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _rig.Dispose();

    /// <summary>Every field of an answer, as if there were nothing to say.</summary>
    private static JsonObject Empty() =>
        JsonNode
            .Parse(
                """
                { "outcome": "", "compared_with": null, "revision": null, "replaced": null, "content_of": null,
                  "changes": null, "losses": null, "reason": null, "since_base": null, "flush_failed": false,
                  "errors": [], "warnings": [], "sources": [], "new_connections": [], "layers_off": 0,
                  "held_passwords": [], "active_now": null }
                """
            )!
            .AsObject();

    private static string Answer(string outcome, params object[] fields)
    {
        var answer = Empty();
        answer["outcome"] = outcome;
        foreach (var (name, value) in fields.SelectMany(f => JsonSerializer.SerializeToNode(f)!.AsObject()))
        {
            Assert.True(answer.ContainsKey(name), name);
            answer[name] = value?.DeepClone();
        }
        return answer.ToJsonString();
    }

    /// <summary>Runs <c>apply</c> or <c>rollback 40</c> in this process, and takes the two paths of this test out.</summary>
    private async Task<(int Code, string Output, string Error)> RunAsync(
        string command,
        string document = "mapvolt.yaml",
        TimeProvider? clock = null,
        string? number = null
    )
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[] args =
            command == "apply"
                ?
                [
                    "apply",
                    document == "-" ? "-" : _rig.Folder.File(document),
                    .. number is null ? [] : new[] { "--base", number },
                ]
                : ["rollback", number ?? "40"];
        using var input = new MemoryStream("version: 1\n"u8.ToArray());
        var code = await Cli.RunAsync([.. args, "--data-dir", _rig.Data], output, error, null, input, clock);
        return (code, Plain(output), Plain(error));

        string Plain(StringWriter text) =>
            text.ToString()
                .Replace($" --data-dir {_rig.Data}", "", StringComparison.Ordinal)
                .Replace(_rig.Folder.Path + "/", "", StringComparison.Ordinal);
    }

    private async Task<(int Code, string Output, string Error)> OfAsync(string command, string answer, string document)
    {
        await using var server = await FalseServer.StartAsync(_rig, answer);
        var ran = await RunAsync(command, document);
        var (what, body) = Assert.Single(server.Requests); // nothing is asked twice
        Assert.Equal(command == "apply" ? "POST /v1/apply" : "POST /v1/rollback?to=40", what);
        Assert.Equal(command == "apply" ? "version: 1\n" : "", System.Text.Encoding.UTF8.GetString(body));
        return ran;
    }

    private async Task PrintsAsync(string command, string text, string answer, string document = "mapvolt.yaml") =>
        Assert.Equal((0, text, ""), await OfAsync(command, answer, document));

    private async Task RefusesAsync(string command, string text, string answer, string document = "mapvolt.yaml") =>
        Assert.Equal((1, "", $"mapvolt: {text}\n"), await OfAsync(command, answer, document));

    private static string Applied(params object[] fields) =>
        Answer(
            "active",
            [
                new
                {
                    compared_with = 41,
                    revision = 42,
                    replaced = 41,
                    changes = Changes,
                    losses = Losses,
                },
                .. fields,
            ]
        );

    private static string RolledBack(params object[] fields) =>
        Answer(
            "active",
            [
                new
                {
                    compared_with = 42,
                    revision = 43,
                    replaced = 42,
                    content_of = 40,
                    changes = Changes,
                    losses = Losses,
                },
                .. fields,
            ]
        );

    private static string NotTakenBack(int revision) =>
        "Not taken back: the data in your tables, their columns, and passwords.\n"
        + "Your own document may still hold what you just took back. Get this revision into a new file:\n"
        + $"  mapvolt show {revision} > mapvolt-{revision}.yaml\n";

    private const string Back =
        "Revision 43 is active and maps are served from it. It has the content of revision 40 and replaces revision 42.\n";
    private const string UndoBack = "To undo: mapvolt rollback 42\n";

    /// <summary>The names that this class uses are those of the server. The tests of the command ask the real one.</summary>
    [Fact]
    public void The_false_server_has_the_fields_of_the_real_one() =>
        Assert.Equal(
            Empty().Select(f => f.Key).Order(StringComparer.Ordinal),
            typeof(ChangeAnswer)
                .GetProperties()
                .Where(p => p.Name != "EqualityContract")
                .Select(p => JsonNamingPolicy.SnakeCaseLower.ConvertName(p.Name))
                .Order(StringComparer.Ordinal)
        );

    [Fact]
    public async Task An_apply_says_what_changed_and_how_to_undo_it()
    {
        await PrintsAsync("apply", $"{Compared}{Active}{Undo}", Applied());
        await PrintsAsync("apply", $"{Compared}{Active}{Undo}", Applied(), "-");
        const string First = "It is the first one, so there is no earlier one to go back to.\n";
        await PrintsAsync(
            "apply",
            $"{Changes}\n\nRevision 1 is active and maps are served from it. {First}",
            Answer("active", new { revision = 1, changes = Changes })
        );
        object warned = new
        {
            warnings = new[]
            {
                new
                {
                    line = 2,
                    column = 5,
                    message = "This system is not offered.",
                },
                new
                {
                    line = 0,
                    column = 0,
                    message = "layers.a: No index.",
                },
            },
        };
        const string Lines = "Warnings:\nmapvolt.yaml:2:5: This system is not offered.\nlayers.a: No index.\n";
        await PrintsAsync(
            "apply",
            $"{Compared}{Lines}Revision 42 is active, with 2 warnings, and maps are served from it.\n{Undo}",
            Applied(warned)
        );
        await PrintsAsync(
            "apply",
            $"{Changes}\n\nWarnings:\nlayers.a: No index.\nRevision 1 is active, with 1 warning, and maps are served from it. {First}",
            Answer(
                "active",
                new { revision = 1, changes = Changes },
                new
                {
                    warnings = new[]
                    {
                        new
                        {
                            line = 0,
                            column = 0,
                            message = "layers.a: No index.",
                        },
                    },
                }
            )
        );
        await PrintsAsync(
            "apply",
            $"{Compared}{Active}1 layer cannot be drawn now. See mapvolt status.\n{Undo}",
            Applied(new { layers_off = 1 })
        );
    }

    [Fact]
    public async Task A_rollback_says_what_it_did_not_take_back()
    {
        await PrintsAsync("rollback", $"{Compared}{Back}{UndoBack}{NotTakenBack(43)}", RolledBack());
        await PrintsAsync(
            "rollback",
            $"{Compared}Revision 43 is active and maps are served from it. It has the content of revision 40.\n{NotTakenBack(43)}",
            RolledBack(new { replaced = (int?)null })
        );
        await PrintsAsync(
            "rollback",
            $"{Compared}{Back}2 layers cannot be drawn now. See mapvolt status.\n{UndoBack}{NotTakenBack(43)}"
                + Held(12, "city")
                + Held(14, "roads"),
            RolledBack(
                new { layers_off = 2 },
                new
                {
                    held_passwords = new[] { new { line = 12, source = "city" }, new { line = 14, source = "roads" } },
                }
            )
        );
        await PrintsAsync(
            "rollback",
            $"{Compared}Warnings:\nlayers.a: No index.\nRevision 43 is active, with 1 warning, and maps are served from it. It "
                + $"has the content of revision 40 and replaces revision 42.\n{UndoBack}{NotTakenBack(43)}",
            RolledBack(
                new
                {
                    warnings = new[]
                    {
                        new
                        {
                            line = 0,
                            column = 0,
                            message = "layers.a: No index.",
                        },
                    },
                }
            )
        );
        // Compared with nothing, so the server may send a list, and it would say nothing true.
        const string Alone =
            "Revision 44 is active and maps are served from it. It has the content of revision 40. The server served no "
            + "revision, so nothing could be compared.\n";
        object none = new
        {
            compared_with = (int?)null,
            replaced = (int?)null,
            revision = 44,
            losses = (string?)null,
        };
        await PrintsAsync("rollback", $"{Alone}{NotTakenBack(44)}", RolledBack(none));
        await PrintsAsync(
            "rollback",
            $"{Alone}2 layers cannot be drawn now. See mapvolt status.\n{NotTakenBack(44)}",
            RolledBack(none, new { layers_off = 2, changes = (string?)null })
        );
        await PrintsAsync(
            "rollback",
            "Warnings:\nrevision 40:12:3: One.\nlayers.a: No index.\nRevision 44 is active, with 2 warnings, and maps are served "
                + "from it. It has the content of revision 40. The server served no revision, so nothing could be compared.\n"
                + NotTakenBack(44),
            RolledBack(
                none,
                new
                {
                    warnings = new[]
                    {
                        new
                        {
                            line = 12,
                            column = 3,
                            message = "One.",
                        },
                        new
                        {
                            line = 0,
                            column = 0,
                            message = "layers.a: No index.",
                        },
                    },
                }
            )
        );

        static string Held(int line, string source) =>
            $"Line {line} of revision 40 holds the password of source {source}. Change that password in the database: stored "
            + "revisions are never deleted.\n";
    }

    [Fact]
    public async Task A_disk_that_did_not_confirm_is_told_before_the_undo_line_and_the_exit_code_stays_0()
    {
        const string Off = "2 layers cannot be drawn now. See mapvolt status.\n";
        const string Line =
            "The disk did not confirm the write: after a power cut the old revision may be live again. Check free space and "
            + "disk errors.\n";
        object failed = new { flush_failed = true };
        object off = new { layers_off = 2 };
        await PrintsAsync("apply", $"{Compared}{Active}{Line}{Undo}", Applied(failed));
        await PrintsAsync("apply", $"{Compared}{Active}{Off}{Line}{Undo}", Applied(failed, off));
        await PrintsAsync(
            "apply",
            $"{Changes}\n\nRevision 1 is active and maps are served from it. It is the first one, so there is no earlier one "
                + $"to go back to.\n{Off}{Line}",
            Answer("active", new { revision = 1, changes = Changes }, failed, off)
        );
        await PrintsAsync(
            "rollback",
            $"{Compared}{Back}{Off}{Line}{UndoBack}{NotTakenBack(43)}",
            RolledBack(failed, off)
        );
        await PrintsAsync(
            "rollback",
            "Revision 44 is active and maps are served from it. It has the content of revision 40. The server served no "
                + $"revision, so nothing could be compared.\n{Off}{Line}{NotTakenBack(44)}",
            RolledBack(
                new
                {
                    compared_with = (int?)null,
                    replaced = (int?)null,
                    revision = 44,
                },
                failed,
                off
            )
        );
    }

    [Fact]
    public async Task Nothing_to_do_is_done_and_names_a_connection_that_waits_for_a_restart()
    {
        (string Command, object Fields, string Text)[] all =
        [
            (
                "apply",
                new { compared_with = 41, revision = 41 },
                "Nothing to apply: the active revision 41 says the same. Nothing was changed, and a changed comment is not stored "
                    + "either.\n"
            ),
            (
                "rollback",
                new
                {
                    compared_with = 40,
                    revision = 40,
                    content_of = 40,
                },
                "Nothing to do: revision 40 is already active.\n"
            ),
            (
                "rollback",
                new
                {
                    compared_with = 43,
                    revision = 43,
                    content_of = 40,
                },
                "Nothing to do: revision 43 is active and has the same content as revision 40. No revision was stored.\n"
            ),
        ];
        foreach (var (command, fields, text) in all)
        {
            await PrintsAsync(command, text, Answer("same", fields));
            await PrintsAsync(
                command,
                text + Moved("city") + Moved("roads"),
                Answer("same", fields, new { new_connections = new[] { "city", "roads" } })
            );
        }

        static string Moved(string source) =>
            $"The file with the connection of source {source} has changed. The server still uses the old connection. Run "
            + "mapvolt plan first: it says whether the new connection works. Then restart the server to use it.\n";
    }
}
