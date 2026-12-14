using System.Text;
using System.Text.Json;

namespace Mapvolt.Config.Tests;

/// <summary>What is stored, and what comes back.</summary>
public sealed class RevisionFileTests
{
    private static readonly DateTimeOffset Time = new(2026, 12, 13, 14, 2, 11, TimeSpan.Zero);

    public static TheoryData<string, string> Texts =>
        new()
        {
            { "the example with its comments", Example.Text },
            { "no line end at the end", "version: 1 # last" },
            { "Windows line ends", "# one\r\nversion: 1\r\n" },
            { "Turkish letters and an emoji", "# İıŞşĞğ \ud83d\ude00\nversion: 1\nserver: { title: Iğdır }\n" },
        };

    [Theory]
    [MemberData(nameof(Texts))]
    [Trait("Revisions", "1")]
    public void A_stored_and_activated_revision_is_read_back_by_a_new_instance(string name, string text)
    {
        using var folder = new RevisionFolder();
        var time = Time.AddTicks(1_234_567); // a fraction of a second, which the file may or may not keep
        RevisionFacts stored;
        using (var writer = RevisionFolder.Writer(folder.Open(new StoppedClock(time))))
        {
            stored = RevisionFolder.Stored(
                writer.Store(RevisionFolder.Document(text), new ActiveRevision(null, false), "ayse")
            );
            RevisionFolder.Activated(writer.Activate(stored.Number));
        }

        var read = folder.Read(stored.Number);

        Assert.Equal(new ActiveRevision(stored.Number, false), folder.Open().ReadActive());
        Assert.Equal(stored, read.Facts);
        Assert.True(text == read.Text, $"The text with {name} came back changed.");
        Assert.Equal((1L, "ayse", null, null), (stored.Number, stored.Author, stored.Parent, stored.ContentOf));
        Assert.Equal(RevisionFolder.Hash(text), stored.Sha256);
        Assert.InRange(stored.Created, time.AddSeconds(-1), time);
        var entry = Assert.Single(folder.Open().List());
        Assert.Equal(new RevisionEntry(1, stored, null, true), entry);
    }

    [Fact]
    [Trait("Revisions", "1")]
    public void A_parsed_document_keeps_its_text()
    {
        Assert.Equal(Example.Text, RevisionFolder.Document(Example.Text).Text);
    }

    [Fact]
    [Trait("Revisions", "1")]
    public void A_rollback_stores_the_old_content_again_and_says_where_it_came_from()
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one", "two");
        using var writer = RevisionFolder.Writer(folder.Open());

        var old = folder.Read(1);
        var stored = RevisionFolder.Stored(
            writer.Store(RevisionFolder.Document(old.Text), new ActiveRevision(2, false), null, contentOf: 1)
        );
        RevisionFolder.Activated(writer.Activate(3));

        Assert.Equal((3L, 2L, 1L, null), (stored.Number, stored.Parent, stored.ContentOf, stored.Author));
        Assert.Equal(stored, folder.Read(3).Facts);
        Assert.Equal(old.Text, folder.Read(3).Text);
        Assert.Equal([3, 2, 1], folder.Open().List().Select(entry => entry.Number));
    }

    /// <summary>The file format, written by hand. The hash is from <c>shasum -a 256</c>.</summary>
    [Fact]
    [Trait("Revisions", "1")]
    public void The_file_format_written_by_hand_is_read()
    {
        using var folder = new RevisionFolder();
        const string Sha = "09bfcc6a14b83e2192b8673677725c84883ee9cd0c70e45c9ec09daa8f2b2847";
        folder.Write("revisions/000042.yaml", "version: 1\n");
        folder.Write(
            "revisions/000042.json",
            $$"""
            { "format": 1, "number": 42, "created": "2026-12-13T14:02:11Z", "author": "ayse",
              "parent": 41, "content_of": null, "sha256": "{{Sha}}" }
            """
        );
        folder.Write("active", "42\n");

        Assert.Equal(new ActiveRevision(42, false), folder.Open().ReadActive());
        var read = folder.Read(42);
        Assert.Equal(new RevisionFacts(42, Time, "ayse", 41, null, Sha), read.Facts);
        Assert.Equal("version: 1\n", read.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Revisions", "5")]
    public void An_empty_or_missing_folder_has_nothing_active_and_is_no_error(bool exists)
    {
        using var folder = new RevisionFolder();
        var path = folder.File("data");
        if (exists)
        {
            Directory.CreateDirectory(path);
        }

        var store = new RevisionStore(path);

        Assert.Equal(new ActiveRevision(null, false), store.ReadActive());
        Assert.Empty(store.List());
        Assert.Null(store.Read(1).Revision);
        RevisionFolder.Refused(RevisionProblem.NotFound, store.Read(1).Error);
        Assert.Equal(exists, Directory.Exists(path)); // reading creates nothing

        using var writer = RevisionFolder.Writer(store);
        Assert.Equal(new ActiveRevision(null, false), store.ReadActive());
        var first = RevisionFolder.Stored(
            writer.Store(RevisionFolder.Document("version: 1"), store.ReadActive(), author: null)
        );
        Assert.Equal((1L, null), (first.Number, first.Parent));
        Assert.Equal(new ActiveRevision(null, false), store.ReadActive()); // stored is not active
        RevisionFolder.Activated(writer.Activate(1));
        Assert.Equal(new ActiveRevision(1, false), store.ReadActive());
    }

    [Fact]
    [Trait("Revisions", "14")]
    public void Stored_files_can_be_read_by_their_owner_only()
    {
        if (!RevisionFolder.HasModes)
        {
            Assert.Skip("Windows has no file modes.");
        }

        using var folder = new RevisionFolder();
        folder.ApplyMany("one", "two");

        string[] files =
        [
            RevisionFolder.Yaml(1),
            RevisionFolder.Json(1),
            RevisionFolder.Yaml(2),
            RevisionFolder.Json(2),
            "active",
            "lock",
        ];
        Assert.All(files, file => Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, folder.Mode(file)));
    }

    [Fact]
    [Trait("Revisions", "14")]
    public void The_files_hold_the_document_as_written_and_the_listed_fields_only()
    {
        using var folder = new RevisionFolder();
        const string Variable = "MAPVOLT_TEST_REVISION_SECRET";
        const string Secret = "Host=h;Password=SECRETMARK";
        var text = $$"""
            version: 1
            sources:
              city: { type: postgis, connection: "env:{{Variable}}" }
            """;
        Environment.SetEnvironmentVariable(Variable, Secret);
        try
        {
            using var writer = RevisionFolder.Writer(folder.Open(new StoppedClock(Time)));
            folder.Apply(writer, "one");
            RevisionFolder.Stored(
                writer.Store(RevisionFolder.Document(text), new ActiveRevision(1, false), "ayse", contentOf: 1)
            );
            RevisionFolder.Activated(writer.Activate(2));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Variable, null);
        }

        Assert.Equal(Encoding.UTF8.GetBytes(text), File.ReadAllBytes(folder.File(RevisionFolder.Yaml(2))));
        Assert.Equal("2\n", File.ReadAllText(folder.File("active")));
        using var facts = JsonDocument.Parse(File.ReadAllBytes(folder.File(RevisionFolder.Json(2))));
        Assert.Equal(
            ["author", "content_of", "created", "format", "number", "parent", "sha256"],
            facts.RootElement.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal)
        );
        Assert.Equal(1, facts.RootElement.GetProperty("format").GetInt32());
        Assert.Equal(2, facts.RootElement.GetProperty("number").GetInt64());
        Assert.Equal(1, facts.RootElement.GetProperty("parent").GetInt64());
        Assert.Equal(1, facts.RootElement.GetProperty("content_of").GetInt64());
        Assert.Equal("ayse", facts.RootElement.GetProperty("author").GetString());
        Assert.Equal(RevisionFolder.Created, facts.RootElement.GetProperty("created").GetString());
        Assert.Equal(RevisionFolder.Hash(text), facts.RootElement.GetProperty("sha256").GetString());
        Assert.All(Directory.EnumerateFiles(folder.Path, "*", SearchOption.AllDirectories), file =>
            Assert.DoesNotContain("SECRETMARK", File.ReadAllText(file), StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Revisions", "14")]
    public void Errors_hold_no_author_and_no_absolute_path()
    {
        const string Author = "ayse-mark";
        using var folder = new RevisionFolder();
        var store = folder.Open();
        var errors = new List<RevisionError?>();
        using (var writer = RevisionFolder.Writer(store))
        {
            folder.Apply(writer, "one", Author);
            folder.Apply(writer, "two", Author);
            folder.Apply(writer, "three", Author);
            var stale = writer.Store(RevisionFolder.Document("version: 1"), new ActiveRevision(1, false), Author);
            errors.Add(RevisionFolder.Refused(RevisionProblem.BaseMoved, stale.Error));
            errors.Add(RevisionFolder.Refused(RevisionProblem.BaseMoved, writer.Activate(1).Error));
            errors.Add(RevisionFolder.Refused(RevisionProblem.NotFound, writer.Activate(99).Error));
            errors.Add(RevisionFolder.Refused(RevisionProblem.Locked, store.TryOpenWriter().Error));
        }

        errors.Add(RevisionFolder.Refused(RevisionProblem.NotFound, store.Read(99).Error));
        var facts = File.ReadAllText(folder.File(RevisionFolder.Json(1)));
        folder.Write(
            RevisionFolder.Json(1),
            facts.Replace("\"format\"", "\"format\": 2, \"was\"", StringComparison.Ordinal)
        );
        errors.Add(RevisionFolder.Refused(RevisionProblem.Newer, store.Read(1).Error));
        folder.Write(
            RevisionFolder.Json(1),
            facts[..(facts.IndexOf(Author, StringComparison.Ordinal) + Author.Length)]
        );
        errors.Add(RevisionFolder.Refused(RevisionProblem.Damaged, store.Read(1).Error));
        folder.Write(RevisionFolder.Yaml(2), "version: 1\n# changed\n");
        errors.Add(RevisionFolder.Refused(RevisionProblem.Damaged, store.Read(2).Error));
        errors.AddRange(store.List().Where(entry => entry.Error is not null).Select(entry => entry.Error));

        Assert.Equal(10, errors.Count);
        Assert.All(errors, error =>
        {
            Assert.DoesNotContain(Author, error!.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(folder.Path, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(Path.GetFileName(folder.Path), error.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    [Trait("Revisions", "14")]
    public void An_author_of_100_characters_is_kept()
    {
        using var folder = new RevisionFolder();
        using var writer = RevisionFolder.Writer(folder.Open());
        var author = string.Concat(Enumerable.Repeat("Şı", 50));

        folder.Apply(writer, "one", author);

        Assert.Equal(author, folder.Read(1).Facts.Author);
    }

    /// <summary>A mistake of the caller, so an argument exception.</summary>
    [Theory]
    [InlineData("101")]
    [InlineData("a\nb")]
    [InlineData("a\u0000b")]
    [InlineData("a\u001b[31mb")]
    [InlineData("a\u0085b")]
    [Trait("Revisions", "14")]
    public void A_longer_author_or_one_with_control_characters_is_not_stored(string author)
    {
        using var folder = new RevisionFolder();
        using var writer = RevisionFolder.Writer(folder.Open());
        var given = author == "101" ? new string('a', 101) : author;

        Assert.ThrowsAny<ArgumentException>(() =>
            writer.Store(RevisionFolder.Document("version: 1"), new ActiveRevision(null, false), given)
        );

        Assert.Empty(folder.Content());
        folder.Apply(writer, "the next attempt works", "ayse");
    }

    /// <summary>The file keeps whole seconds in UTC. The part below a second is cut off and never rounded up.</summary>
    [Theory]
    [InlineData("2026-12-13T14:02:11.0000000+00:00")]
    [InlineData("2026-12-13T14:02:11.9999999+00:00")]
    [InlineData("2026-12-13T17:02:11.5000000+03:00")]
    [InlineData("2026-12-13T08:32:11.5000001-05:30")]
    [Trait("Revisions", "1")]
    public void The_time_is_kept_to_the_second_in_utc(string now)
    {
        using var folder = new RevisionFolder();
        var clock = new StoppedClock(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture));
        using var writer = RevisionFolder.Writer(folder.Open(clock));

        var stored = folder.Store(writer, "one");

        Assert.Equal((Time, TimeSpan.Zero), (stored.Created, stored.Created.Offset));
        Assert.Equal(stored, folder.Read(1).Facts);
        Assert.Contains(
            $"\"{RevisionFolder.Created}\"",
            File.ReadAllText(folder.File(RevisionFolder.Json(1))),
            StringComparison.Ordinal
        );
    }

    /// <summary>These two fields may be missing, every other one is required.</summary>
    [Fact]
    [Trait("Revisions", "12")]
    public void Facts_without_author_and_content_of_are_read_as_null()
    {
        using var folder = new RevisionFolder();
        const string Text = "version: 1\n";
        folder.Write(RevisionFolder.Yaml(1), Text);
        folder.Write(
            RevisionFolder.Json(1),
            $$"""{ "format": 1, "number": 1, "created": "{{RevisionFolder.Created}}", "parent": null, "sha256": "{{RevisionFolder.Hash(Text)}}" }"""
        );

        Assert.Equal((null, null), (folder.Read(1).Facts.Author, folder.Read(1).Facts.ContentOf));
    }

    /// <summary>A log line or a failed assertion prints a record. The author is a name, the text may hold a secret.</summary>
    [Fact]
    [Trait("Revisions", "14")]
    public void Printing_a_result_shows_no_author_and_no_document()
    {
        using var folder = new RevisionFolder();
        using var writer = RevisionFolder.Writer(folder.Open());
        var document = RevisionFolder.Document("version: 1\n# TEXTMARK\n");

        var stored = writer.Store(document, new ActiveRevision(null, false), "AUTHORMARK");
        object[] results =
        [
            stored,
            stored.Stored!,
            folder.Open().Read(1),
            folder.Open().Read(1).Revision!,
            folder.Open().List()[0],
        ];

        Assert.Equal("AUTHORMARK", folder.Read(1).Facts.Author);
        Assert.All(results, result =>
        {
            Assert.DoesNotContain("AUTHORMARK", result.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("TEXTMARK", result.ToString(), StringComparison.Ordinal);
        });
    }
}
