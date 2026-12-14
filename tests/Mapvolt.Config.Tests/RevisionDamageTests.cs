using System.Text;

namespace Mapvolt.Config.Tests;

/// <summary>Damaged and newer files, and a folder that cannot be written.</summary>
public sealed class RevisionDamageTests
{
    private const string Text = "version: 1\n# the second one\n";

    private static readonly string Good = RevisionFolder.Facts(2, 1, RevisionFolder.Hash(Text));

    /// <summary>A name for the damage, the damaged file of revision 2, and its content. Null: the file is missing.</summary>
    public static TheoryData<string, string, string?> Damages
    {
        get
        {
            var yaml = RevisionFolder.Yaml(2);
            var json = RevisionFolder.Json(2);
            return new()
            {
                { "document empty", yaml, "" },
                { "document cut", yaml, Text[..^5] },
                { "document one byte changed", yaml, Text.Replace("second", "sekond", StringComparison.Ordinal) },
                { "document one byte more", yaml, Text + "\n" },
                { "document missing", yaml, null },
                { "facts empty", json, "" },
                { "facts cut", json, Good[..(Good.Length / 2)] },
                { "facts without the last brace", json, Good.TrimEnd()[..^1] },
                { "facts of zeros", json, new string('\0', Good.Length) },
                { "facts null", json, "null" },
                { "facts a list", json, "[" + Good + "]" },
                {
                    "hash one digit changed",
                    json,
                    Good.Replace(RevisionFolder.Hash(Text), OtherHash(), StringComparison.Ordinal)
                },
                { "hash cut", json, Good.Replace(RevisionFolder.Hash(Text), "ab", StringComparison.Ordinal) },
                {
                    "number of another revision",
                    json,
                    Good.Replace("\"number\": 2", "\"number\": 3", StringComparison.Ordinal)
                },
                { "number a text", json, Good.Replace("\"number\": 2", "\"number\": \"x\"", StringComparison.Ordinal) },
                {
                    "time not a time",
                    json,
                    Good.Replace(RevisionFolder.Created, "yesterday", StringComparison.Ordinal)
                },
                { "parent zero", json, Good.Replace("\"parent\": 1", "\"parent\": 0", StringComparison.Ordinal) },
                { "parent a text", json, Good.Replace("\"parent\": 1", "\"parent\": \"1\"", StringComparison.Ordinal) },
                { "author too long", json, Good.Replace("ayse", new string('a', 101), StringComparison.Ordinal) },
                { "author with an escape code", json, Good.Replace("ayse", "\\u001b[2J", StringComparison.Ordinal) },
                { "author a number", json, Good.Replace("\"ayse\"", "5", StringComparison.Ordinal) },
                {
                    "content_of negative",
                    json,
                    Good.Replace("\"content_of\": null", "\"content_of\": -1", StringComparison.Ordinal)
                },
                { "format zero", json, Good.Replace("\"format\": 1", "\"format\": 0", StringComparison.Ordinal) },
                { "format missing", json, Without("format") },
                { "number missing", json, Without("number") },
                { "created missing", json, Without("created") },
                { "parent missing", json, Without("parent") },
                { "sha256 missing", json, Without("sha256") },
                { "facts above 64 KB", json, Good + new string(' ', 65_537 - Encoding.UTF8.GetByteCount(Good)) },
            };
        }
    }

    [Theory]
    [MemberData(nameof(Damages))]
    [Trait("Revisions", "11")]
    public void A_damaged_active_revision_is_reported_by_file_and_no_other_is_chosen(
        string damage,
        string file,
        string? content
    )
    {
        using var folder = new RevisionFolder();
        folder.WriteRevision(1, null, RevisionFolder.Text("one"));
        folder.WriteRevision(2, 1, Text);
        folder.Write("active", "2\n");
        Assert.Equal(Text, folder.Read(2).Text); // good before the damage
        if (content is null)
        {
            File.Delete(folder.File(file));
        }
        else
        {
            folder.Write(file, content);
        }

        var store = folder.Open();
        var read = store.Read(2);
        Assert.True(read.Revision is null, $"{damage}: it was read.");
        // A hash that does not fit may be blamed on either of the two files.
        Assert.Matches(@"000002\.(json|yaml)", RevisionFolder.Refused(RevisionProblem.Damaged, read.Error).Message);

        var active = store.ReadActive();
        Assert.True(active is { Number: 2 } or { Number: null, IsDamaged: true }, $"{damage}: {active}");
        Assert.Equal(RevisionFolder.Text("one"), folder.Read(1).Text);
        var entries = store.List();
        Assert.Equal([2, 1], entries.Select(entry => entry.Number));
        Assert.Null(entries[0].Facts);
        RevisionFolder.Refused(RevisionProblem.Damaged, entries[0].Error);
        Assert.NotNull(entries[1].Facts);
        Assert.Null(entries[1].Error);

        // The repair: store again on what ReadActive says.
        using var writer = RevisionFolder.Writer(store);
        Assert.Equal(3, folder.Apply(writer, "repaired").Number);
        Assert.Equal(RevisionFolder.Text("repaired"), folder.Read(3).Text);
    }

    [Fact]
    [Trait("Revisions", "11")]
    public void A_damaged_revision_cannot_be_activated()
    {
        using var folder = new RevisionFolder();
        folder.WriteRevision(1, null, RevisionFolder.Text("one"));
        folder.Write("active", "1\n");
        folder.WriteRevision(2, 1, Text);
        folder.Write(RevisionFolder.Yaml(2), Text + "#");
        var before = folder.Content();
        using var writer = RevisionFolder.Writer(folder.Open());

        RevisionFolder.Refused(RevisionProblem.Damaged, writer.Activate(2).Error);

        Assert.Equal(before, folder.Content());
        Assert.Equal(new ActiveRevision(1, false), folder.Open().ReadActive());
    }

    [Fact]
    [Trait("Revisions", "11")]
    public void Behind_a_damaged_link_nobody_knows_what_was_active()
    {
        using var folder = new RevisionFolder();
        folder.WriteRevision(1, null, RevisionFolder.Text("one"));
        folder.WriteRevision(2, 1, Text);
        folder.WriteRevision(3, 2, RevisionFolder.Text("three"));
        folder.Write("active", "3\n");
        folder.Write(RevisionFolder.Json(2), "{");

        var entries = folder.Open().List();

        Assert.Equal([3, 2, 1], entries.Select(entry => entry.Number));
        Assert.True(entries[0].WasActive);
        Assert.Null(entries[2].WasActive);
    }

    public static TheoryData<string, string> BadPointers =>
        new()
        {
            { "empty", "" },
            { "only a line end", "\n" },
            { "zeros", "\0\0" },
            { "a word", "abc\n" },
            { "negative", "-1\n" },
            { "zero", "0\n" },
            { "a fraction", "1.5\n" },
            { "two numbers", "1 2\n" },
            { "two lines", "1\n2\n" },
            { "more than 64 bits", "99999999999999999999\n" },
            { "more than 32 bytes", new string('0', 31) + "2\n" },
        };

    [Theory]
    [MemberData(nameof(BadPointers))]
    [Trait("Revisions", "11")]
    public void A_bad_file_active_is_damaged_and_can_be_repaired(string damage, string content)
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one", "two");
        folder.Write("active", content);

        CheckDamagedAndRepair(folder, damage);
    }

    [Fact]
    [Trait("Revisions", "11")]
    public void A_missing_file_active_is_damaged_if_a_revision_has_a_parent()
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one", "two");
        File.Delete(folder.File("active"));

        CheckDamagedAndRepair(folder, "missing");
    }

    private static void CheckDamagedAndRepair(RevisionFolder folder, string damage)
    {
        var store = folder.Open();
        var damaged = new ActiveRevision(null, true);
        Assert.True(store.ReadActive() == damaged, $"{damage}: {store.ReadActive()}");
        Assert.Equal([2, 1], store.List().Select(entry => entry.Number));
        Assert.Equal(RevisionFolder.Text("one"), folder.Read(1).Text);
        using var writer = RevisionFolder.Writer(store);
        var document = RevisionFolder.Document(Text);

        // Damaged is not the same as "nothing is active yet".
        RevisionFolder.Refused(
            RevisionProblem.BaseMoved,
            writer.Store(document, new ActiveRevision(null, false), null).Error
        );
        Assert.Equal(damaged, store.ReadActive());
        var stored = RevisionFolder.Stored(writer.Store(document, damaged, null));
        Assert.Equal((3L, null), (stored.Number, stored.Parent));
        Assert.Equal(damaged, store.ReadActive()); // only Activate repairs
        RevisionFolder.Activated(writer.Activate(3));
        Assert.Equal(new ActiveRevision(3, false), store.ReadActive());
        Assert.Equal(Text, folder.Read(3).Text);

        // What was active before the repair cannot be known.
        Assert.Equal(
            [(3L, true), (2L, null), (1L, null)],
            store.List().Select(entry => (entry.Number, entry.WasActive))
        );
    }

    /// <summary>A circle cannot come from the store, only from a changed file. It must not hang the history.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    [Trait("Revisions", "11")]
    public async Task A_circle_of_parents_does_not_hang_the_list(long parentOfOne)
    {
        using var folder = new RevisionFolder();
        folder.WriteRevision(1, parentOfOne, RevisionFolder.Text("one"));
        folder.WriteRevision(2, 1, Text);
        folder.Write("active", "2\n");

        var list = await Task.Run(() => folder.Open().List(), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        Assert.Equal([2, 1], list.Select(entry => entry.Number));
    }

    /// <summary>The limits are 64 KB and 16 MB. Below both meanings of KB and MB a file is read.</summary>
    [Fact]
    [Trait("Revisions", "11")]
    public void Files_up_to_the_limits_are_read_and_larger_ones_are_damaged()
    {
        using var folder = new RevisionFolder();
        var below = "version: 1\n#" + new string('x', 16_000_000 - 12);
        folder.WriteRevision(1, null, below);
        var facts = File.ReadAllText(folder.File(RevisionFolder.Json(1)));
        folder.Write(RevisionFolder.Json(1), facts + new string(' ', 64_000 - Encoding.UTF8.GetByteCount(facts)));
        var above = below + new string('x', (16 * 1024 * 1024) + 1 - below.Length);
        folder.WriteRevision(2, 1, above);

        Assert.True(below == folder.Read(1).Text);
        Assert.Null(folder.Open().Read(2).Revision);
        RevisionFolder.Refused(RevisionProblem.Damaged, folder.Open().Read(2).Error);
    }

    [Theory]
    [InlineData(
        """{ "format": 2, "number": 7, "created": "2026-12-13T14:02:11Z", "author": null, "parent": 1, "content_of": null, "sha256": "HASH" }"""
    )]
    [InlineData("""{ "format": 2, "number": 7, "other": { "meaning": [1] } }""")]
    [Trait("Revisions", "12")]
    public void Facts_of_a_newer_format_are_refused_with_both_numbers(string facts)
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one");
        folder.Write(RevisionFolder.Yaml(7), Text);
        folder.Write(
            RevisionFolder.Json(7),
            facts.Replace("HASH", RevisionFolder.Hash(Text), StringComparison.Ordinal)
        );
        using var writer = RevisionFolder.Writer(folder.Open());

        var read = folder.Open().Read(7);
        var activated = writer.Activate(7);

        Assert.Null(read.Revision);
        Assert.All([read.Error, activated.Error, folder.Open().List()[0].Error], error =>
        {
            RevisionFolder.Refused(RevisionProblem.Newer, error);
            Assert.Matches(@"(?<!\d)2(?!\d)", error!.Message);
            Assert.Matches(@"(?<!\d)1(?!\d)", error.Message);
        });
        Assert.Equal(new ActiveRevision(1, false), folder.Open().ReadActive());
    }

    [Fact]
    [Trait("Revisions", "12")]
    public void A_field_that_this_server_does_not_know_is_ignored()
    {
        using var folder = new RevisionFolder();
        folder.Write(RevisionFolder.Yaml(1), Text);
        folder.Write(
            RevisionFolder.Json(1),
            RevisionFolder
                .Facts(1, null, RevisionFolder.Hash(Text))
                .Replace("{", "{ \"reviewed_by\": { \"name\": [null] },", StringComparison.Ordinal)
        );

        Assert.Equal(Text, folder.Read(1).Text);
        Assert.Equal("ayse", folder.Read(1).Facts.Author);
    }

    /// <summary>The facts are of this format, the document is not. The store gives the text, and Parse refuses it.</summary>
    [Fact]
    [Trait("Revisions", "12")]
    public void A_stored_document_of_a_newer_version_is_refused_by_parse_with_both_numbers()
    {
        using var folder = new RevisionFolder();
        folder.WriteRevision(7, null, "version: 2\nnew_key: true\n");
        folder.Write("active", "7\n");

        var parsed = ConfigurationDocument.Parse(folder.Read(7).Text);

        Assert.False(parsed.IsValid);
        var error = Assert.Single(parsed.Errors);
        Assert.Contains("version 2", error.Message, StringComparison.Ordinal);
        Assert.Contains("version 1", error.Message, StringComparison.Ordinal);
        Assert.Equal(new ActiveRevision(7, false), folder.Open().ReadActive());
    }

    [Fact]
    [Trait("Revisions", "13")]
    public void A_folder_that_cannot_be_written_gives_an_exception_and_changes_nothing()
    {
        if (!RevisionFolder.HasModes)
        {
            Assert.Skip("Windows has no file modes.");
        }

        Assert.False(Environment.IsPrivilegedProcess, "Run this test as a normal user: root may write everywhere.");
        using var folder = new RevisionFolder();
        using var writer = RevisionFolder.Writer(folder.Open());
        folder.Apply(writer, "one");
        var active = new ActiveRevision(1, false);
        var document = RevisionFolder.Document(Text);
        var before = folder.Content();

        RevisionFolder.SetMode(folder.File("revisions"), writable: false);
        ThrowsFromDisk(() => writer.Store(document, active, null));
        Assert.Equal(before, folder.Content());
        Assert.Equal(active, folder.Open().ReadActive());
        RevisionFolder.SetMode(folder.File("revisions"), writable: true);

        var number = RevisionFolder.Stored(writer.Store(document, active, null)).Number;
        before = folder.Content();
        RevisionFolder.SetMode(folder.Path, writable: false);
        ThrowsFromDisk(() => writer.Activate(number));
        Assert.Equal(before, folder.Content());
        Assert.Equal(active, folder.Open().ReadActive());
        RevisionFolder.SetMode(folder.Path, writable: true);

        RevisionFolder.Activated(writer.Activate(number));
        Assert.Equal(new ActiveRevision(number, false), folder.Open().ReadActive());
    }

    [Fact]
    [Trait("Revisions", "13")]
    public void Without_the_right_to_create_the_lock_file_there_is_an_exception_and_reading_works()
    {
        if (!RevisionFolder.HasModes)
        {
            Assert.Skip("Windows has no file modes.");
        }

        Assert.False(Environment.IsPrivilegedProcess, "Run this test as a normal user: root may write everywhere.");
        using var folder = new RevisionFolder();
        folder.WriteRevision(1, null, Text);
        folder.Write("active", "1\n");
        RevisionFolder.SetMode(folder.Path, writable: false);

        ThrowsFromDisk(() => folder.Open().TryOpenWriter());
        Assert.Equal(new ActiveRevision(1, false), folder.Open().ReadActive());
        Assert.Equal(Text, folder.Read(1).Text);

        RevisionFolder.SetMode(folder.Path, writable: true);
        using var writer = RevisionFolder.Writer(folder.Open());
        folder.Apply(writer, "two");
    }

    private static void ThrowsFromDisk(Func<object> action)
    {
        var exception = Assert.ThrowsAny<Exception>(action);
        Assert.True(exception is IOException or UnauthorizedAccessException, exception.ToString());
    }

    private static string OtherHash()
    {
        var hash = RevisionFolder.Hash(Text);
        return (hash[0] == '0' ? '1' : '0') + hash[1..];
    }

    /// <summary>The good facts without one field.</summary>
    private static string Without(string field)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(Good)!.AsObject();
        Assert.True(node.Remove(field));
        return node.ToJsonString();
    }

    /// <summary>"There is no such revision" would hide that the active one is lost.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Revisions", "11")]
    public void An_active_revision_whose_files_are_lost_is_damaged(bool documentIsLeft)
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one", "two");
        File.Delete(folder.File(RevisionFolder.Json(2)));
        if (!documentIsLeft)
        {
            File.Delete(folder.File(RevisionFolder.Yaml(2)));
        }

        Assert.Equal(new ActiveRevision(2, false), folder.Open().ReadActive());
        var error = RevisionFolder.Refused(RevisionProblem.Damaged, folder.Open().Read(2).Error);
        Assert.Contains("000002", error.Message, StringComparison.Ordinal);
    }

    /// <summary>What stands in the place of a file that the store reads.</summary>
    public enum Place
    {
        Folder,
        LinkToItself,
        LinkToNothing,
    }

    /// <summary>This is damage and not a missing permission, and one such file must not hide the whole history.</summary>
    [Theory]
    [InlineData("yaml", Place.Folder)]
    [InlineData("json", Place.Folder)]
    [InlineData("yaml", Place.LinkToItself)]
    [InlineData("json", Place.LinkToItself)]
    [InlineData("yaml", Place.LinkToNothing)]
    [InlineData("json", Place.LinkToNothing)]
    [Trait("Revisions", "11")]
    public void Something_else_in_the_place_of_a_revision_file_is_damage(string kind, Place place)
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one", "two", "three");
        Replace(folder, kind == "yaml" ? RevisionFolder.Yaml(2) : RevisionFolder.Json(2), place);

        var read = Record.Exception(() => RevisionFolder.Refused(RevisionProblem.Damaged, folder.Open().Read(2).Error));
        var list = Record.Exception(() =>
            Assert.Equal([3, 1], folder.Open().List().Where(entry => entry.Error is null).Select(entry => entry.Number))
        );

        Assert.True(read is null && list is null, $"Read: {read?.Message}\nList: {list?.Message}");
    }

    [Theory]
    [InlineData(Place.Folder)]
    [InlineData(Place.LinkToItself)]
    [Trait("Revisions", "11")]
    public void Something_else_in_the_place_of_active_is_damage(Place place)
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one", "two");
        Replace(folder, "active", place);

        Assert.Equal(new ActiveRevision(null, true), folder.Open().ReadActive());
        Assert.Equal([2, 1], folder.Open().List().Select(entry => entry.Number));
    }

    /// <summary>The first revision has no parent, so only the link itself shows that there was a pointer.</summary>
    [Fact]
    [Trait("Revisions", "11")]
    public void A_link_to_nothing_in_the_place_of_active_is_not_a_first_start()
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one");
        Replace(folder, "active", Place.LinkToNothing);

        Assert.Equal(new ActiveRevision(null, true), folder.Open().ReadActive());
    }

    private static void Replace(RevisionFolder folder, string relative, Place place)
    {
        if (OperatingSystem.IsWindows() && place != Place.Folder)
        {
            Assert.Skip("Windows needs a special right to create a link.");
        }

        var path = folder.File(relative);
        File.Delete(path);
        switch (place)
        {
            case Place.Folder:
                Directory.CreateDirectory(path);
                break;
            case Place.LinkToItself:
                File.CreateSymbolicLink(path, Path.GetFileName(path));
                break;
            case Place.LinkToNothing:
                File.CreateSymbolicLink(path, "nothing");
                break;
        }
    }

    [Fact]
    [Trait("Revisions", "11")]
    public void A_document_that_fits_its_hash_but_is_not_utf_8_is_damaged()
    {
        using var folder = new RevisionFolder();
        byte[] content = [.. "version: 1\n# "u8, 0xC3, 0x28, (byte)'\n'];
        folder.Write(RevisionFolder.Yaml(1), content);
        folder.Write(RevisionFolder.Json(1), RevisionFolder.Facts(1, null, RevisionFolder.Hash(content)));

        var error = RevisionFolder.Refused(RevisionProblem.Damaged, folder.Open().Read(1).Error);

        Assert.Contains("000001.yaml", error.Message, StringComparison.Ordinal);
    }

    /// <summary>The limits are 16 MiB and 64 KiB, and the limit itself is still allowed.</summary>
    [Fact]
    [Trait("Revisions", "11")]
    public void Files_of_exactly_the_limit_are_read()
    {
        using var folder = new RevisionFolder();
        var text = "version: 1\n#" + new string('x', (16 * 1024 * 1024) - 12);
        folder.WriteRevision(1, null, text);
        var facts = File.ReadAllText(folder.File(RevisionFolder.Json(1)));
        folder.Write(RevisionFolder.Json(1), facts + new string(' ', (64 * 1024) - Encoding.UTF8.GetByteCount(facts)));

        Assert.True(text == folder.Read(1).Text);
    }

    /// <summary>A missing right is not damage, because a repair would lose the pointer.</summary>
    [Fact]
    [Trait("Revisions", "13")]
    public void Without_the_right_to_read_active_there_is_an_exception_and_no_repair()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no file modes.");
        }

        Assert.False(Environment.IsPrivilegedProcess, "Run this test as a normal user: root may read everything.");
        using var folder = new RevisionFolder();
        folder.ApplyMany("one", "two");
        using var writer = RevisionFolder.Writer(folder.Open());
        folder.SetReadable("active", readable: false);

        Assert.Throws<UnauthorizedAccessException>(() => folder.Open().ReadActive());
        Assert.Throws<UnauthorizedAccessException>(() =>
            writer.Store(RevisionFolder.Document(Text), new ActiveRevision(null, true), null)
        );

        folder.SetReadable("active", readable: true);
        Assert.Equal(new ActiveRevision(2, false), folder.Open().ReadActive());
        Assert.Equal([2, 1], folder.Open().List().Select(entry => entry.Number));
    }

    /// <summary>The flush is replaced, because no permission rule makes it fail alone on every system.</summary>
    [Fact]
    [Trait("Revisions", "13")]
    public void A_failed_second_flush_is_an_exception_in_store_and_a_warning_in_activate()
    {
        using var folder = new RevisionFolder();
        var fails = false;
        var flushed = new List<string>();
        var store = new RevisionStore(folder.Path)
        {
            SecondFlush = file =>
            {
                flushed.Add(Path.GetFileName(file));
                Assert.True(File.Exists(file), "The flush comes after the rename.");
                if (fails)
                {
                    throw new IOException("test");
                }
            },
        };
        using var writer = RevisionFolder.Writer(store);
        folder.Apply(writer, "one");
        Assert.Equal(["000001.json", "active"], flushed);
        var active = new ActiveRevision(1, false);

        // The document is there and whole, but not known to be on the disk: the caller must not go on by itself.
        fails = true;
        ThrowsFromDisk(() => writer.Store(RevisionFolder.Document(Text), active, null));
        fails = false;
        Assert.Equal(active, folder.Open().ReadActive());
        Assert.Equal(Text, folder.Read(2).Text);
        Assert.Equal((3L, 1L), (folder.Store(writer, "three").Number, folder.Read(3).Facts.Parent));

        // The switch has happened.
        fails = true;
        var result = writer.Activate(3);
        fails = false;
        Assert.Null(result.Error);
        Assert.NotNull(result.Warning);
        Assert.Contains("3", result.Warning, StringComparison.Ordinal);
        Assert.DoesNotContain(folder.Path, result.Warning, StringComparison.Ordinal);
        Assert.Equal(new ActiveRevision(3, false), folder.Open().ReadActive());
        Assert.Equal((4L, 3L), (folder.Apply(writer, "four").Number, folder.Read(4).Facts.Parent));
    }

    /// <summary>One file without permission must not hide the history. Reading that revision alone is an exception.</summary>
    [Theory]
    [InlineData("yaml")]
    [InlineData("json")]
    [Trait("Revisions", "13")]
    public void A_revision_without_the_right_to_read_it_is_an_entry_with_an_error(string kind)
    {
        if (!RevisionFolder.HasModes)
        {
            Assert.Skip("Windows has no file modes.");
        }

        Assert.False(Environment.IsPrivilegedProcess, "Run this test as a normal user: root may read everything.");
        using var folder = new RevisionFolder();
        folder.ApplyMany("one", "two", "three");
        folder.SetReadable(kind == "yaml" ? RevisionFolder.Yaml(2) : RevisionFolder.Json(2), readable: false);

        Assert.Throws<UnauthorizedAccessException>(() => folder.Open().Read(2));
        var entries = folder.Open().List();

        Assert.Equal([3, 2, 1], entries.Select(entry => entry.Number));
        Assert.Equal([true, false, true], entries.Select(entry => entry.Error is null));
        Assert.Contains("000002", entries[1].Error!.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(folder.Path, entries[1].Error!.Message, StringComparison.Ordinal);
    }

    /// <summary>The revision that active names is in the list, also when nothing is left of it.</summary>
    [Fact]
    [Trait("Revisions", "11")]
    public void The_list_shows_an_active_revision_whose_files_are_lost()
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one", "two");
        File.Delete(folder.File(RevisionFolder.Json(2)));
        File.Delete(folder.File(RevisionFolder.Yaml(2)));

        var entries = folder.Open().List();

        Assert.Equal([(2L, true), (1L, null)], entries.Select(entry => (entry.Number, entry.WasActive)));
        RevisionFolder.Refused(RevisionProblem.Damaged, entries[0].Error);
    }

    /// <summary>Without active and with a revision that cannot be read, "nothing is active yet" would be a guess.</summary>
    [Fact]
    [Trait("Revisions", "11")]
    public void A_missing_file_active_is_damaged_if_a_revision_cannot_be_read()
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one", "two");
        File.Delete(folder.File("active"));
        folder.Write(RevisionFolder.Json(2), "{");

        Assert.Equal(new ActiveRevision(null, true), folder.Open().ReadActive());
    }
}
