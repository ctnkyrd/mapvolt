namespace Mapvolt.Config.Tests;

/// <summary>
/// What is left when a file cannot be written to its end, as on a full disk. Nothing may take the space that the next try
/// needs, and nothing may go that is a revision or belongs to somebody else.
/// </summary>
public sealed class RevisionCleanupTests
{
    private const string Document = "000002.yaml";
    private const string Facts = "000002.json.tmp";

    [Theory]
    [InlineData(Document)]
    [InlineData(Facts)]
    public void A_revision_that_cannot_be_written_leaves_no_file_and_the_next_one_takes_its_number(string failing)
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one");
        var before = folder.Content();
        var isFull = true;
        var written = 0L;
        using var writer = RevisionFolder.Writer(Store(folder, stream =>
            {
                if (isFull && Path.GetFileName(stream.Name) == failing)
                {
                    written = stream.Length;
                    throw new IOException("full");
                }
            }));

        var error = Assert.Throws<IOException>(() => folder.Store(writer, "two"));

        Assert.Equal("full", error.Message);
        Assert.True(written > 0, "The file was not there when the disk was full.");
        Assert.Equal(before, folder.Content());
        isFull = false;
        Assert.Equal(2, folder.Apply(writer, "two").Number);
        Assert.Equal(RevisionFolder.Text("two"), folder.Read(2).Text);
    }

    [Fact]
    public void A_pointer_that_cannot_be_written_leaves_no_file()
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one");
        using var writer = RevisionFolder.Writer(Store(folder, stream =>
            {
                if (Path.GetFileName(stream.Name) == "active.000002.tmp")
                {
                    throw new IOException("full");
                }
            }));
        folder.Store(writer, "two");
        var before = folder.Content();

        Assert.Throws<IOException>(() => writer.Activate(2));

        Assert.Equal(before, folder.Content());
    }

    /// <summary>A writer that the lock did not stop has taken the name between the two files.</summary>
    [Theory]
    [InlineData(Facts)]
    [InlineData("000002.json")]
    public void A_file_of_somebody_else_is_never_deleted(string theirs)
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one");
        using var writer = RevisionFolder.Writer(Store(folder, stream =>
            {
                if (Path.GetFileName(stream.Name) == Document)
                {
                    folder.Write($"revisions/{theirs}", "theirs");
                }
            }));

        Assert.Throws<IOException>(() => folder.Store(writer, "two"));

        Assert.Equal("theirs", File.ReadAllText(folder.File($"revisions/{theirs}")));
        // From the rename on, an error does not say whether the revision exists, so its document stays.
        Assert.Equal(theirs != Facts, File.Exists(folder.File($"revisions/{Document}")));
        Assert.Equal(new ActiveRevision(1, false), folder.Open().ReadActive());
    }

    [Fact]
    public void A_revision_whose_second_flush_fails_stays_whole()
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one");
        var store = new RevisionStore(folder.Path) { SecondFlush = _ => throw new IOException("full") };
        using var writer = RevisionFolder.Writer(store);

        Assert.Throws<IOException>(() => folder.Store(writer, "two"));

        Assert.Equal(RevisionFolder.Text("two"), folder.Read(2).Text);
        Assert.Equal(new ActiveRevision(1, false), folder.Open().ReadActive());
    }

    private static RevisionStore Store(RevisionFolder folder, Action<FileStream> flush) =>
        new(folder.Path) { FirstFlush = flush };
}
