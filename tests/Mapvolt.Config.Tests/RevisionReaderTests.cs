using System.Diagnostics;

namespace Mapvolt.Config.Tests;

/// <summary>Reading needs no lock, and never sees a moment in between.</summary>
public sealed class RevisionReaderTests
{
    [Fact]
    [Trait("Revisions", "8")]
    public async Task Reading_during_five_seconds_of_activation_never_gives_damaged_or_nothing()
    {
        using var folder = new RevisionFolder();
        using var writer = RevisionFolder.Writer(folder.Open());
        folder.Apply(writer, "first");
        using var end = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var readers = Enumerable
            .Range(0, 2)
            .Select(_ =>
                Task.Factory.StartNew(
                    () => ReadUntil(folder, end.Token),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                )
            )
            .ToArray();

        long last = 1;
        try
        {
            var document = RevisionFolder.Document("version: 1\n");
            for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(5); )
            {
                var stored = writer.Store(document, new ActiveRevision(last, false), null);
                last = RevisionFolder.Stored(stored).Number;
                RevisionFolder.Activated(writer.Activate(last));
            }
        }
        finally
        {
            await end.CancelAsync();
            await Task.WhenAll(readers);
        }

        Assert.True(last > 10, $"Only {last} activations: the test proves nothing.");
        Assert.All(readers, reader => Assert.True(reader.Result > 100, $"Only {reader.Result} reads."));
    }

    private static int ReadUntil(RevisionFolder folder, CancellationToken end)
    {
        var store = folder.Open();
        var reads = 0;
        long last = 1;
        while (!end.IsCancellationRequested)
        {
            var active = store.ReadActive();
            Assert.True(active is { Number: not null, IsDamaged: false }, $"read {reads}: {active}");
            Assert.True(active.Number >= last, $"read {reads}: {active.Number} after {last}");
            last = active.Number.Value;
            Assert.Null(store.Read(last).Error);
            reads++;
        }

        return reads;
    }

    /// <summary>
    /// A Docker Desktop folder hides <c>active</c> for a moment while it is replaced. The store makes five tries,
    /// 10 ms apart, so a gap below 40 ms must not be seen. The gap is measured: a round in which the machine was too
    /// slow to keep it short does not count, and is done again.
    /// </summary>
    [Fact]
    [Trait("Revisions", "8")]
    public async Task A_short_moment_without_the_file_active_is_not_seen()
    {
        const int Rounds = 10;
        using var folder = new RevisionFolder();
        using var outside = new RevisionFolder();
        folder.ApplyMany("one", "two");
        var active = folder.File("active");
        var hidden = outside.File("hidden");
        var counted = 0;

        for (var attempt = 0; counted < Rounds; attempt++)
        {
            Assert.True(attempt < 50 * Rounds, $"The machine is too busy: only {counted} gaps were short enough.");
            var gap = Stopwatch.StartNew();
            File.Move(active, hidden);
            var reading = Task.Run(() => folder.Open().ReadActive(), TestContext.Current.CancellationToken);
            Thread.Sleep(15);
            File.Move(hidden, active);
            var length = gap.Elapsed;
            var read = await reading;

            if (length < TimeSpan.FromMilliseconds(38))
            {
                Assert.Equal(new ActiveRevision(2, false), read);
                counted++;
            }
        }
    }

    /// <summary>
    /// The list reads many files, and meanwhile somebody applies. Either the old or the new state is fine. But every
    /// revision here was active and none is damaged, so "unknown" or "never" for one of the first is wrong.
    /// </summary>
    [Fact]
    [Trait("Revisions", "8")]
    public async Task A_list_during_an_apply_knows_what_was_active()
    {
        const int First = 60;
        const int Lists = 10;
        var longest = TimeSpan.FromSeconds(60); // not a wait: only a list that hangs reaches it
        using var folder = new RevisionFolder();
        var filling = "version: 1\n#" + new string('x', 1_000_000);
        for (var number = 1; number <= First; number++)
        {
            folder.WriteRevision(number, number == 1 ? null : number - 1, filling);
        }

        folder.Write("active", $"{First}\n");
        using var writer = RevisionFolder.Writer(folder.Open());
        var lists = 0;
        var reader = Task.Run(
            () =>
            {
                var wrong = 0;
                for (var store = folder.Open(); lists < Lists; Interlocked.Increment(ref lists))
                {
                    wrong += store.List().Any(entry => entry.Number <= First && entry.WasActive != true) ? 1 : 0;
                }

                return wrong;
            },
            TestContext.Current.CancellationToken
        );

        // The writer goes on until the reader has its lists, so that every list has applies beside it on any disk.
        var applied = 0;
        for (var clock = Stopwatch.StartNew(); !reader.IsCompleted; applied++)
        {
            Assert.True(
                clock.Elapsed < longest,
                $"Only {Volatile.Read(ref lists)} of {Lists} lists in {longest.TotalSeconds} s, beside {applied} applies."
            );
            folder.Apply(writer, "next");
        }

        var wrong = await reader;
        Assert.True(applied >= Lists, $"Only {applied} applies beside {Lists} lists: the test proves nothing.");
        Assert.True(wrong == 0, $"{wrong} of {Lists} lists did not know that the first revisions were active.");
    }

    /// <summary>
    /// The history is never deleted, so a list must not hold all documents at once. The process has a heap of 64 MiB,
    /// the 80 documents are 80 MB. Reading them one after the other needs a small part of that.
    /// </summary>
    [Fact]
    [Trait("Revisions", "8")]
    public async Task A_list_does_not_hold_all_documents_in_memory()
    {
        const int Revisions = 80;
        using var folder = new RevisionFolder();
        var filling = "version: 1\n#" + new string('x', 1_000_000);
        for (var number = 1; number <= Revisions; number++)
        {
            folder.WriteRevision(number, number == 1 ? null : number - 1, filling);
        }

        folder.Write("active", $"{Revisions}\n");
        using var worker = RevisionWorker.Start("list", folder.Path, heapMegabytes: 64);

        Assert.Equal($"listed {Revisions}", await worker.NextLineAsync());
    }
}
