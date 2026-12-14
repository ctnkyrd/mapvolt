namespace Mapvolt.Config.Tests;

/// <summary>The base check, the chain of parents and the numbers.</summary>
public sealed class RevisionOrderTests
{
    private static readonly ConfigurationDocument Document = RevisionFolder.Document("version: 1\n");

    [Fact]
    [Trait("Revisions", "2")]
    public void A_store_on_a_base_that_moved_writes_nothing_and_names_the_revision_in_between()
    {
        using var folder = new RevisionFolder();
        using var writer = RevisionFolder.Writer(folder.Open());
        for (var number = 1; number <= 7; number++)
        {
            folder.Apply(writer, $"number {number}");
        }

        var before = folder.Content();

        // The operator planned against 6, then somebody applied 7.
        var result = writer.Store(Document, new ActiveRevision(6, false), "ayse");

        Assert.Null(result.Stored);
        Assert.Matches(@"(?<!\d)0*7(?!\d)", RevisionFolder.Refused(RevisionProblem.BaseMoved, result.Error).Message);
        Assert.Equal(before, folder.Content());
        Assert.Equal(8, RevisionFolder.Stored(writer.Store(Document, new ActiveRevision(7, false), "ayse")).Number);
    }

    public static TheoryData<bool, long?, bool> WrongBases =>
        new()
        {
            // something active, expected number, expected damage
            { true, null, false },
            { true, null, true },
            { true, 3, false },
            { false, 1, false },
            { false, null, true },
        };

    [Theory]
    [MemberData(nameof(WrongBases))]
    [Trait("Revisions", "2")]
    public void Any_other_expectation_than_the_truth_is_refused(bool active, long? number, bool damaged)
    {
        using var folder = new RevisionFolder();
        using var writer = RevisionFolder.Writer(folder.Open());
        if (active)
        {
            folder.Apply(writer, "one");
        }

        var before = folder.Content();

        var result = writer.Store(Document, new ActiveRevision(number, damaged), null);

        Assert.Null(result.Stored);
        RevisionFolder.Refused(RevisionProblem.BaseMoved, result.Error);
        Assert.Equal(before, folder.Content());
    }

    [Fact]
    [Trait("Revisions", "3")]
    public void Of_two_revisions_on_one_parent_only_the_first_can_be_activated()
    {
        using var folder = new RevisionFolder();
        using var writer = RevisionFolder.Writer(folder.Open());
        folder.Apply(writer, "one");
        Assert.Equal((2L, 1L), NumberAndParent(folder.Store(writer, "two")));
        Assert.Equal((3L, 1L), NumberAndParent(folder.Store(writer, "three")));

        RevisionFolder.Activated(writer.Activate(2));
        var second = writer.Activate(3);

        RevisionFolder.Refused(RevisionProblem.BaseMoved, second.Error);
        Assert.Equal(new ActiveRevision(2, false), folder.Open().ReadActive());
        Assert.Equal(
            [(3L, false), (2L, true), (1L, true)],
            folder.Open().List().Select(entry => (entry.Number, entry.WasActive))
        );
    }

    [Fact]
    [Trait("Revisions", "3")]
    public void Of_two_first_revisions_only_one_can_be_activated()
    {
        using var folder = new RevisionFolder();
        using var writer = RevisionFolder.Writer(folder.Open());
        folder.Store(writer, "one");
        folder.Store(writer, "two");

        RevisionFolder.Activated(writer.Activate(2));

        RevisionFolder.Refused(RevisionProblem.BaseMoved, writer.Activate(1).Error);
        Assert.Equal(new ActiveRevision(2, false), folder.Open().ReadActive());
    }

    [Fact]
    [Trait("Revisions", "3")]
    public void An_older_or_missing_revision_cannot_be_activated()
    {
        using var folder = new RevisionFolder();
        using var writer = RevisionFolder.Writer(folder.Open());
        folder.Apply(writer, "one");
        folder.Apply(writer, "two");
        var before = folder.Content();

        RevisionFolder.Refused(RevisionProblem.BaseMoved, writer.Activate(1).Error);
        RevisionFolder.Refused(RevisionProblem.NotFound, writer.Activate(3).Error);

        Assert.Equal(before, folder.Content());
    }

    /// <summary>Eight threads use one writer: every revision gets its own number, and one activation wins.</summary>
    [Fact]
    [Trait("Revisions", "3")]
    public async Task Calls_at_the_same_time_on_one_writer_run_one_after_the_other()
    {
        const int Threads = 8;
        using var folder = new RevisionFolder();
        using var writer = RevisionFolder.Writer(folder.Open());
        folder.Apply(writer, "one");
        var expected = new ActiveRevision(1, false);

        var stored = await TogetherAsync(Threads, _ => RevisionFolder.Stored(writer.Store(Document, expected, null)));
        var activated = await TogetherAsync(Threads, index => writer.Activate(stored[index].Number));

        Assert.Equal(Enumerable.Range(2, Threads).Select(n => (long)n), stored.Select(facts => facts.Number).Order());
        Assert.All(stored, facts => Assert.Equal(facts, folder.Read(facts.Number).Facts));
        var winner = Assert.Single(stored, facts => activated[stored.IndexOf(facts)].Error is null);
        Assert.Equal(new ActiveRevision(winner.Number, false), folder.Open().ReadActive());
        Assert.All(activated.Where(result => result.Error is not null), result =>
            RevisionFolder.Refused(RevisionProblem.BaseMoved, result.Error)
        );
    }

    [Theory]
    [InlineData("revisions/000007.yaml", 8)]
    [InlineData("revisions/000007.json.tmp", 8)]
    [InlineData("revisions/000007.json", 8)]
    [InlineData("revisions/999999.yaml", 1_000_000)]
    [InlineData("revisions/1000000.yaml", 1_000_001)]
    [Trait("Revisions", "4")]
    public void A_number_is_used_up_by_any_file_that_has_it(string leftover, long next)
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one");
        folder.Write(leftover, "");
        using var writer = RevisionFolder.Writer(folder.Open());

        var stored = folder.Apply(writer, "two");

        Assert.Equal((next, 1L), NumberAndParent(stored));
        Assert.Equal(stored, folder.Read(next).Facts);
        Assert.Equal(next, folder.Open().List()[0].Number);
        Assert.Equal(0, new FileInfo(folder.File(leftover)).Length); // nothing is deleted or overwritten
    }

    [Fact]
    [Trait("Revisions", "4")]
    public void The_number_of_a_revision_that_was_never_active_is_not_used_again()
    {
        using var folder = new RevisionFolder();
        using (var writer = RevisionFolder.Writer(folder.Open()))
        {
            folder.Apply(writer, "one");
            folder.Store(writer, "two, never active");
        }

        using var next = RevisionFolder.Writer(folder.Open());

        Assert.Equal((3L, 1L), NumberAndParent(folder.Apply(next, "three")));
        Assert.Equal(RevisionFolder.Text("two, never active"), folder.Read(2).Text);
    }

    /// <summary>
    /// <c>active</c> names a revision whose files are lost. That is damage. It is open whether
    /// <c>ReadActive</c> or <c>Read</c> reports it, so this test takes what <c>ReadActive</c> says as the base.
    /// </summary>
    [Fact]
    [Trait("Revisions", "4")]
    public void The_number_in_active_is_used_up_also_without_its_files()
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one");
        folder.Write("active", "42\n");
        var active = folder.Open().ReadActive();
        Assert.True(active is { Number: 42 } or { Number: null, IsDamaged: true }, active.ToString());
        Assert.Null(folder.Open().Read(42).Revision);
        using var writer = RevisionFolder.Writer(folder.Open());

        Assert.Equal(43, folder.Apply(writer, "next").Number);
    }

    [Fact]
    [Trait("Revisions", "4")]
    public void The_list_is_sorted_by_number_and_not_by_name()
    {
        using var folder = new RevisionFolder();
        folder.WriteRevision(999_999, null, "version: 1\n");
        folder.WriteRevision(1_000_000, 999_999, "version: 1\n");
        folder.Write("active", "1000000\n");

        Assert.Equal(
            [(1_000_000L, true), (999_999L, true)],
            folder.Open().List().Select(entry => (entry.Number, entry.WasActive))
        );
    }

    private static (long, long?) NumberAndParent(RevisionFacts facts) => (facts.Number, facts.Parent);

    /// <summary>Runs the action on threads of their own that all start at the same moment.</summary>
    private static async Task<List<T>> TogetherAsync<T>(int threads, Func<int, T> action)
    {
        using var start = new Barrier(threads);
        var tasks = Enumerable
            .Range(0, threads)
            .Select(index =>
                Task.Factory.StartNew(
                    () =>
                    {
                        start.SignalAndWait(TestContext.Current.CancellationToken);
                        return action(index);
                    },
                    TestContext.Current.CancellationToken,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                )
            );
        return [.. await Task.WhenAll(tasks)];
    }

    /// <summary>
    /// <c>active</c> was lost, and instead of a repair somebody activates the first revision, the only one without a
    /// parent. Refusing it passes. If it is accepted, the history must not say that 2 and 3 were never active.
    /// </summary>
    [Fact]
    [Trait("Revisions", "3")]
    public void Going_back_to_the_first_revision_after_a_loss_does_not_deny_what_was_active()
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one", "two", "three");
        folder.Write("active", "");
        using var writer = RevisionFolder.Writer(folder.Open());

        writer.Activate(1);

        Assert.DoesNotContain(folder.Open().List(), entry => entry.WasActive == false);
    }

    /// <summary>The old first revision is refused, and the repair is still possible.</summary>
    [Fact]
    [Trait("Revisions", "3")]
    public void After_a_loss_an_old_first_revision_is_refused_and_a_new_one_repairs()
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one", "two", "three");
        folder.Write("active", "");
        using var writer = RevisionFolder.Writer(folder.Open());
        var before = folder.Content();

        RevisionFolder.Refused(RevisionProblem.BaseMoved, writer.Activate(1).Error);

        Assert.Equal(before, folder.Content());
        Assert.Equal((4L, null), NumberAndParent(folder.Apply(writer, "repaired")));
    }

    /// <summary>
    /// Neither of the two first revisions has a parent. 2 was active and the pointer is lost, then 1 is activated.
    /// Refusing it passes. If it is accepted, the list must not say that 2 was never active: it cannot know.
    /// </summary>
    [Fact]
    [Trait("Revisions", "3")]
    public void A_lost_pointer_between_two_first_revisions_does_not_deny_what_was_active()
    {
        using var folder = new RevisionFolder();
        using var writer = RevisionFolder.Writer(folder.Open());
        folder.Store(writer, "one");
        folder.Store(writer, "two");
        RevisionFolder.Activated(writer.Activate(2));
        folder.Write("active", "");

        writer.Activate(1);

        Assert.DoesNotContain(folder.Open().List(), entry => entry.Number == 2 && entry.WasActive == false);
    }

    /// <summary>
    /// Another writer got past a lock that does not work and replaces the pointer right after the switch. The second
    /// flush plays that writer. The caller must not be told that its revision is active.
    /// </summary>
    [Fact]
    [Trait("Revisions", "3")]
    public void A_pointer_that_somebody_else_replaced_after_the_switch_is_noticed()
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one");
        var store = new RevisionStore(folder.Path)
        {
            SecondFlush = file =>
            {
                if (Path.GetFileName(file) == "active")
                {
                    folder.Write("active", "3\n");
                }
            },
        };
        using var writer = RevisionFolder.Writer(store);
        folder.Store(writer, "two");
        folder.Store(writer, "three");

        var error = RevisionFolder.Refused(RevisionProblem.BaseMoved, writer.Activate(2).Error);

        Assert.Matches(@"(?<!\d)3(?!\d)", error.Message);
    }

    /// <summary>An error says what to do next, and plan is not always it.</summary>
    [Fact]
    [Trait("Revisions", "3")]
    public void The_texts_name_the_step_that_helps()
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one", "two");
        var store = folder.Open();
        using var writer = RevisionFolder.Writer(store);

        Assert.Equal("Revision 2 is already active. Nothing was changed.", writer.Activate(2).Error?.Message);
        Assert.Contains("not delete", store.TryOpenWriter().Error!.Message, StringComparison.Ordinal);
        Assert.Contains("server", store.TryOpenWriter().Error!.Message, StringComparison.Ordinal);

        folder.Write("active", "");
        Assert.All(
            [writer.Activate(2).Error, writer.Store(Document, new ActiveRevision(2, false), null).Error],
            error =>
            {
                Assert.Contains("epair", error!.Message, StringComparison.Ordinal);
                Assert.DoesNotContain("plan", error.Message, StringComparison.Ordinal);
            }
        );
    }

    /// <summary>A folder with the name of a file takes its place too. Otherwise every store fails from then on.</summary>
    [Theory]
    [InlineData("revisions/000002.yaml")]
    [InlineData("revisions/000002.json.tmp")]
    [InlineData("revisions/000002.json")]
    [Trait("Revisions", "4")]
    public void A_number_is_used_up_by_a_folder_that_has_it(string name)
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one");
        Directory.CreateDirectory(folder.File(name));
        using var writer = RevisionFolder.Writer(folder.Open());

        var exceptions = Enumerable.Range(0, 3).Select(_ => Record.Exception(() => folder.Store(writer, "two")));

        Assert.Equal([null, null, null], exceptions.Select(exception => exception?.Message));
    }

    /// <summary>
    /// The second guard, for a place where the lock does not work (a host and a container on one shared
    /// folder): another writer takes the same number between the moment this one has chosen it and the moment it
    /// writes. The clock is asked in between, so it plays the other writer. The second and third case are also the
    /// failure between the document and the rename.
    /// </summary>
    [Theory]
    [InlineData("revisions/000002.yaml")]
    [InlineData("revisions/000002.json.tmp")]
    [InlineData("revisions/000002.json")]
    [Trait("Revisions", "6")]
    public void A_file_that_appears_while_a_revision_is_stored_is_never_replaced(string name)
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one");
        var clock = new ClockWithAnEvent(() => folder.Write(name, "of somebody else"));
        using var writer = RevisionFolder.Writer(folder.Open(clock));

        Assert.Throws<IOException>(() => folder.Store(writer, "two"));

        Assert.Equal("of somebody else", File.ReadAllText(folder.File(name)));
        Assert.Equal(new ActiveRevision(1, false), folder.Open().ReadActive());
        Assert.Null(folder.Open().Read(2).Revision);
        Assert.Equal((3L, 1L), NumberAndParent(folder.Apply(writer, "three")));
        Assert.Equal(RevisionFolder.Text("three"), folder.Read(3).Text);
    }

    /// <summary>Does something once, when somebody asks for the time.</summary>
    private sealed class ClockWithAnEvent(Action once) : TimeProvider
    {
        private Action? _once = once;

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Exchange(ref _once, null)?.Invoke();
            return base.GetUtcNow();
        }
    }
}
