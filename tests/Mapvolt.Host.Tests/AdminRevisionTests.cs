using System.Text;
using Mapvolt.Config.Tests;

namespace Mapvolt.Host.Tests;

/// <summary><c>history</c> and <c>show</c>: what is stored, whole or not at all.</summary>
[Trait("Package", "Admin")]
public sealed class AdminRevisionTests : IDisposable
{
    private readonly AdminRig _rig = new();

    public void Dispose() => _rig.Dispose();

    /// <summary>The cells of the table: two spaces or more stand between them.</summary>
    private static string[] Rows(string text) =>
        [
            .. text.TrimEnd('\n')
                .Split('\n')
                .Select(l =>
                    string.Join(
                        '|',
                        l.Split("  ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    )
                ),
        ];

    /// <summary>
    /// Revision 2 was stored without a parent, as a repair does, so nobody knows what was active before it. Revision 3 was
    /// stored on it and never activated.
    /// </summary>
    [Fact]
    public async Task The_history_shows_every_revision_with_its_state()
    {
        _rig.Folder.WriteRevision(1, null, RevisionFolder.Text("one"));
        _rig.Folder.WriteRevision(2, null, RevisionFolder.Text("two"));
        _rig.Folder.WriteRevision(3, 2, RevisionFolder.Text("three"));
        _rig.Folder.WriteRevision(4, 2, RevisionFolder.Text("two"));
        var facts = File.ReadAllText(_rig.Folder.File(RevisionFolder.Json(4)));
        _rig.Folder.Write(RevisionFolder.Json(4), facts.Replace("\"content_of\": null", "\"content_of\": 2"));
        _rig.Folder.WriteRevision(5, 4, RevisionFolder.Text("five"));
        _rig.Folder.Write(RevisionFolder.Yaml(5), RevisionFolder.Text("fife"));
        _rig.Folder.Write("active", "4\n");
        await using var host = await _rig.ServeAsync();

        var rows = Rows(await _rig.AnswerAsync("history"));

        const string Stored = "2026-12-13 14:02:11";
        Assert.StartsWith(
            "5|-|damaged|revisions/000005.yaml does not match the hash in revisions/000005.json.",
            rows[1],
            StringComparison.Ordinal
        );
        rows[1] = "";
        Assert.Equal(
            [
                "Revision|Stored (UTC)|State|Note",
                "",
                $"4|{Stored}|active|content of 2",
                $"3|{Stored}|never active",
                $"2|{Stored}|was active",
                $"1|{Stored}|unknown",
            ],
            rows
        );
    }

    [Fact]
    public async Task Without_a_readable_pointer_the_history_names_the_repair()
    {
        _rig.Folder.ApplyMany("one", "two");
        _rig.Folder.Write("active", "x");
        await using var host = await _rig.ServeAsync(untilReady: false);

        await SaysAsync(
            "'active' is damaged or missing, so no revision is marked active. Make one live with mapvolt rollback N."
        );
        File.Delete(_rig.Folder.File("active"));
        Directory.CreateDirectory(_rig.Folder.File("active"));
        await SaysAsync(
            "'active' is a folder, so no revision is marked active. Remove it, then run mapvolt rollback N."
        );
        Assert.Equal(
            "mapvolt: 'active' cannot be read, so it is not known which revision is live. Give a number: see mapvolt "
                + "history.\n",
            await _rig.FailsAsync("show")
        );
        Assert.Equal(RevisionFolder.Text("one"), await _rig.AnswerAsync("show", "1"));

        async Task SaysAsync(string first)
        {
            var rows = Rows(await _rig.AnswerAsync("history"));
            Assert.Equal((first, 4), (rows[0], rows.Length));
            Assert.All(rows[2..], row => Assert.EndsWith("|unknown", row, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Without_a_revision_both_say_what_to_do()
    {
        await using var host = await _rig.ServeAsync();

        Assert.Equal(
            "No revision is stored yet. Apply a document: mapvolt apply mapvolt.yaml\n",
            await _rig.AnswerAsync("history")
        );
        Assert.Equal(
            "mapvolt: No revision is active, so there is nothing to show. mapvolt history lists the stored ones.\n",
            await _rig.FailsAsync("show")
        );
    }

    [Fact]
    public async Task A_long_history_is_never_cut()
    {
        for (var number = 1; number <= 2000; number++)
        {
            _rig.Folder.WriteRevision(number, number == 1 ? null : number - 1, "version: 1\n");
        }
        _rig.Folder.Write("active", "2000\n");
        await using var host = await _rig.ServeAsync();

        var rows = Rows(await _rig.AnswerAsync("history"));

        Assert.Equal(Enumerable.Range(1, 2000).Reverse().Select(n => $"{n}"), rows[1..].Select(r => r.Split('|')[0]));
    }

    /// <summary>The bytes are the document, so a file made of them has the same hash. No line end is added or changed.</summary>
    [Fact]
    public async Task A_document_is_shown_byte_for_byte()
    {
        const string First = "# Göller ve ırmaklar\r\nversion: 1\r\n# \u202e no end";
        _rig.Folder.WriteRevision(1, null, First);
        _rig.Folder.WriteRevision(2, 1, RevisionFolder.Text("two"));
        _rig.Folder.Write("active", "2\n");
        await using var host = await _rig.ServeAsync();

        Assert.Equal(Encoding.UTF8.GetBytes(First), (await _rig.RunAsync("show", "1")).Bytes);
        Assert.Equal(Encoding.UTF8.GetBytes(RevisionFolder.Text("two")), (await _rig.RunAsync("show")).Bytes);
        var file = _rig.Folder.File("copy");
        var program = Path.Combine(AppContext.BaseDirectory, "mapvolt");
        var shell = await _rig.RunAsync("/bin/sh", ["-c", "\"$0\" show 1 > \"$1\"", program, file]);
        Assert.Equal((0, "", ""), (shell.Code, shell.Text, shell.Error));
        Assert.Equal(RevisionFolder.Hash(First), RevisionFolder.Hash(File.ReadAllBytes(file)));

        // On a terminal nobody sees such a sign, so it stands as its number.
        string[] typed = OperatingSystem.IsMacOS()
            ? ["-q", "/dev/null", program, "show", "1"]
            : ["-qec", $"'{program}' show 1", "/dev/null"];
        var terminal = await _rig.RunAsync("script", typed);
        Assert.Contains(@"# \u202E no end", terminal.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202e", terminal.Text, StringComparison.Ordinal);
        Assert.Contains("Göller ve ırmaklar", terminal.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_revision_that_cannot_be_shown_is_an_error()
    {
        _rig.Folder.ApplyMany("one", "two", "three");
        _rig.Folder.Write(RevisionFolder.Yaml(1), RevisionFolder.Text("eno"));
        var facts = File.ReadAllText(_rig.Folder.File(RevisionFolder.Json(2)));
        _rig.Folder.Write(RevisionFolder.Json(2), facts.Replace("\"format\": 1", "\"format\": 2"));
        await using var host = await _rig.ServeAsync();

        foreach (var number in new[] { 1, 2 })
        {
            Assert.Equal(
                $"mapvolt: Revision {number} cannot be read: {_rig.Folder.Open().Read(number).Error!.Message}\n",
                await _rig.FailsAsync("show", $"{number}")
            );
        }
        Assert.Equal(
            "mapvolt: There is no revision 99. List them with mapvolt history.\n",
            await _rig.FailsAsync("show", "99")
        );
    }
}
