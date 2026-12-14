namespace Mapvolt.Config.Tests;

/// <summary>
/// The directory as a kill leaves it after each step of a store and an activation, built by hand. A reader
/// finds the old or the new revision, and the next store and activate work.
/// </summary>
public sealed class RevisionStateTests
{
    private const string Text = "version: 1\n# the second one\n";

    private static readonly string Facts = RevisionFolder.Facts(2, 1, RevisionFolder.Hash(Text));

    /// <summary>The kill came after this step, or in the middle of it.</summary>
    public enum Step
    {
        StoreInYaml,
        StoreAfterYaml,
        StoreInFacts,
        StoreAfterFacts,
        StoreAfterRename,
        ActivateInFile,
        ActivateAfterFile,
        ActivateAfterRename,
    }

    [Theory]
    [InlineData(Step.StoreInYaml, false, 1)]
    [InlineData(Step.StoreAfterYaml, false, 1)]
    [InlineData(Step.StoreInFacts, false, 1)]
    [InlineData(Step.StoreAfterFacts, false, 1)]
    [InlineData(Step.StoreAfterRename, true, 1)]
    [InlineData(Step.ActivateInFile, true, 1)]
    [InlineData(Step.ActivateAfterFile, true, 1)]
    [InlineData(Step.ActivateAfterRename, true, 2)]
    [Trait("Revisions", "6")]
    public void After_a_kill_the_reader_finds_the_old_or_the_new_revision_and_work_goes_on(
        Step step,
        bool exists,
        long active
    )
    {
        using var folder = new RevisionFolder();
        folder.WriteRevision(1, null, RevisionFolder.Text("one"));
        folder.Write("active", "1\n");
        Build(folder, step);
        var before = folder.Content();

        var store = folder.Open();
        Assert.Equal(new ActiveRevision(active, false), store.ReadActive());
        Assert.Equal(RevisionFolder.Text("one"), folder.Read(1).Text);
        if (exists)
        {
            Assert.Equal((2L, 1L), (folder.Read(2).Facts.Number, folder.Read(2).Facts.Parent));
            Assert.Equal(Text, folder.Read(2).Text);
            Assert.Equal(
                [(2L, active == 2), (1L, true)],
                store.List().Select(entry => (entry.Number, entry.WasActive))
            );
        }
        else
        {
            Assert.Null(store.Read(2).Revision);
            RevisionFolder.Refused(RevisionProblem.NotFound, store.Read(2).Error);
            Assert.Equal([1], store.List().Select(entry => entry.Number));
        }

        Assert.Equal(before, folder.Content()); // reading repairs nothing

        using var writer = RevisionFolder.Writer(store);
        var next = folder.Apply(writer, "three");

        Assert.Equal((3L, active), (next.Number, next.Parent));
        Assert.Equal(RevisionFolder.Text("three"), folder.Read(3).Text);
        Assert.Equal("3\n", File.ReadAllText(folder.File("active")));
    }

    [Theory]
    [InlineData(Step.StoreAfterRename)]
    [InlineData(Step.ActivateInFile)]
    [InlineData(Step.ActivateAfterFile)]
    [Trait("Revisions", "6")]
    public void A_revision_that_was_stored_before_the_kill_can_still_be_activated(Step step)
    {
        using var folder = new RevisionFolder();
        folder.WriteRevision(1, null, RevisionFolder.Text("one"));
        folder.Write("active", "1\n");
        Build(folder, step);
        using var writer = RevisionFolder.Writer(folder.Open());

        RevisionFolder.Activated(writer.Activate(2));

        Assert.Equal(new ActiveRevision(2, false), folder.Open().ReadActive());
        Assert.All(folder.Open().List(), entry => Assert.True(entry.WasActive));
    }

    /// <summary>The very first store: there is no old revision to fall back to.</summary>
    [Theory]
    [InlineData(Step.StoreInYaml)]
    [InlineData(Step.StoreAfterYaml)]
    [InlineData(Step.StoreInFacts)]
    [InlineData(Step.StoreAfterFacts)]
    [Trait("Revisions", "6")]
    public void After_a_kill_in_the_first_store_nothing_is_active(Step step)
    {
        using var folder = new RevisionFolder();
        Build(folder, step);

        Assert.Equal(new ActiveRevision(null, false), folder.Open().ReadActive());
        Assert.Empty(folder.Open().List());
        using var writer = RevisionFolder.Writer(folder.Open());
        Assert.Equal((3L, null), (folder.Apply(writer, "three").Number, folder.Read(3).Facts.Parent));
    }

    private static void Build(RevisionFolder folder, Step step)
    {
        const string Temporary = "revisions/000002.json.tmp";
        folder.Write(RevisionFolder.Yaml(2), step == Step.StoreInYaml ? Text[..9] : Text);
        switch (step)
        {
            case Step.StoreInFacts:
                folder.Write(Temporary, Facts[..40]);
                break;
            case Step.StoreAfterFacts:
                folder.Write(Temporary, Facts);
                break;
            case >= Step.StoreAfterRename:
                folder.Write(RevisionFolder.Json(2), Facts);
                break;
        }

        switch (step)
        {
            case Step.ActivateInFile:
                folder.Write("active.000002.tmp", "");
                break;
            case Step.ActivateAfterFile:
                folder.Write("active.000002.tmp", "2\n");
                break;
            case Step.ActivateAfterRename:
                folder.Write("active", "2\n");
                break;
        }
    }

    /// <summary>The first revision is stored, and the kill comes before it is active. That is no lost pointer.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1\n")]
    [Trait("Revisions", "6")]
    public void After_a_kill_before_the_first_activation_nothing_is_active_and_it_can_be_done(string? leftover)
    {
        using var folder = new RevisionFolder();
        folder.WriteRevision(1, null, RevisionFolder.Text("one"));
        if (leftover is not null)
        {
            folder.Write("active.000001.tmp", leftover);
        }

        Assert.Equal(new ActiveRevision(null, false), folder.Open().ReadActive());
        Assert.Equal([(1L, false)], folder.Open().List().Select(entry => (entry.Number, entry.WasActive)));
        using var writer = RevisionFolder.Writer(folder.Open());
        RevisionFolder.Activated(writer.Activate(1));
        Assert.Equal(new ActiveRevision(1, false), folder.Open().ReadActive());
    }

    /// <summary>Whatever lies at the temporary name of the pointer is removed, not followed and not reused.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Revisions", "6")]
    public void A_link_or_a_read_only_leftover_at_the_temporary_name_does_no_harm(bool link)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no file modes and needs a special right to create a link.");
        }

        using var folder = new RevisionFolder();
        folder.ApplyMany("one");
        using var writer = RevisionFolder.Writer(folder.Open());
        folder.Store(writer, "two");
        folder.Write("victim", "precious");
        var temporary = folder.File("active.000002.tmp");
        if (link)
        {
            File.CreateSymbolicLink(temporary, folder.File("victim"));
        }
        else
        {
            folder.Write("active.000002.tmp", "old");
            folder.SetReadable("active.000002.tmp", readable: false);
        }

        RevisionFolder.Activated(writer.Activate(2));

        Assert.Equal("precious", File.ReadAllText(folder.File("victim")));
        Assert.Null(new FileInfo(folder.File("active")).LinkTarget);
        Assert.Equal("2\n", File.ReadAllText(folder.File("active")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, folder.Mode("active"));
    }
}
