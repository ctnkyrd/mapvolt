using System.Diagnostics;

namespace Mapvolt.Config.Tests;

/// <summary>One writer at a time, also between processes.</summary>
public sealed class RevisionLockTests
{
    [Fact]
    [Trait("Revisions", "9")]
    public void A_second_writer_in_the_same_process_is_refused_until_the_first_is_disposed()
    {
        using var folder = new RevisionFolder();
        var store = folder.Open();
        using (var first = RevisionFolder.Writer(store))
        {
            RefusedAsLocked(store);
            RefusedAsLocked(folder.Open());
            folder.Apply(first, "the refused ones have not broken the lock");
            RefusedAsLocked(store);
        }

        Assert.True(File.Exists(folder.File("lock")));
        using var next = RevisionFolder.Writer(store);
        folder.Apply(next, "two");
    }

    [Fact]
    [Trait("Revisions", "9")]
    public async Task Another_process_is_refused_while_this_one_holds_the_lock()
    {
        using var folder = new RevisionFolder();
        using var writer = RevisionFolder.Writer(folder.Open());
        var facts = folder.Apply(writer, "one");
        using var worker = RevisionWorker.Start("probe", folder.Path);

        Assert.Equal("Locked", await worker.NextLineAsync());
        Assert.Equal("no writer", await worker.NextLineAsync());
        Assert.Equal("active 1", await worker.NextLineAsync()); // reading needs no lock
        Assert.Equal(facts.Sha256, await worker.NextLineAsync());
    }

    [Fact]
    [Trait("Revisions", "9")]
    public async Task A_killed_process_gives_the_lock_back_within_a_second_and_the_file_stays()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no signals.");
        }

        using var folder = new RevisionFolder();
        folder.ApplyMany("one");
        var store = folder.Open();
        using var worker = RevisionWorker.Start("hold", folder.Path);
        Assert.Equal("locked", await worker.NextLineAsync());
        RefusedAsLocked(store);
        Assert.Equal(new ActiveRevision(1, false), store.ReadActive());

        worker.Kill();
        var clock = Stopwatch.StartNew();
        var result = store.TryOpenWriter();
        while (result.Writer is null && clock.Elapsed < TimeSpan.FromSeconds(1))
        {
            result = store.TryOpenWriter();
        }

        Assert.Null(result.Error);
        using var writer = result.Writer;
        Assert.NotNull(writer);
        Assert.True(File.Exists(folder.File("lock")));
        folder.Apply(writer, "two");
    }

    [Fact]
    [Trait("Revisions", "9")]
    public void A_lock_file_that_lies_there_without_an_owner_blocks_nobody()
    {
        using var folder = new RevisionFolder();
        folder.Write("lock", "");

        using var writer = RevisionFolder.Writer(folder.Open());

        folder.Apply(writer, "one");
    }

    [Fact]
    [Trait("Revisions", "10")]
    public async Task Where_locks_do_nothing_writing_is_refused_and_reading_works()
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one");
        var before = folder.Content();
        using var worker = RevisionWorker.Start("probe", folder.Path, lockingOff: true);

        Assert.Equal("LocksUnavailable", await worker.NextLineAsync());
        Assert.Equal("no writer", await worker.NextLineAsync());
        Assert.Equal("active 1", await worker.NextLineAsync());
        Assert.Equal(folder.Read(1).Facts.Sha256, await worker.NextLineAsync());
        Assert.Equal(before, folder.Content());
    }

    private static void RefusedAsLocked(RevisionStore store)
    {
        var result = store.TryOpenWriter();
        Assert.Null(result.Writer);
        RevisionFolder.Refused(RevisionProblem.Locked, result.Error);
    }

    [Fact]
    [Trait("Revisions", "9")]
    public void A_disposed_writer_changes_nothing_any_more()
    {
        using var folder = new RevisionFolder();
        var writer = RevisionFolder.Writer(folder.Open());
        folder.Apply(writer, "one");
        folder.Store(writer, "two");
        writer.Dispose();
        var before = folder.Content();

        Assert.Throws<ObjectDisposedException>(() => folder.Store(writer, "three"));
        Assert.Throws<ObjectDisposedException>(() => writer.Activate(2));

        Assert.Equal(before, folder.Content());
        Assert.Equal(new ActiveRevision(1, false), folder.Open().ReadActive());
    }

    /// <summary>The second call must not give back the lock that somebody else has by now.</summary>
    [Fact]
    [Trait("Revisions", "9")]
    public void Disposing_twice_does_not_release_the_lock_of_the_next_writer()
    {
        using var folder = new RevisionFolder();
        var store = folder.Open();
        var first = RevisionFolder.Writer(store);
        first.Dispose();
        using var second = RevisionFolder.Writer(store);

        first.Dispose();

        RefusedAsLocked(store);
        folder.Apply(second, "one");
    }
}
