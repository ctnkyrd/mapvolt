using Mapvolt.Config;
using Mapvolt.Config.Tests;
using static Mapvolt.Host.Tests.ApplyRig;

namespace Mapvolt.Host.Tests;

/// <summary>
/// <c>apply</c> and <c>rollback</c> when the disk fails. Revision 1 is served, and what fails is the second flush of a file,
/// or what the test does to the directory at that moment. <see cref="ApplyRig.CheckedAsync"/> checks that the maps go on,
/// and every test starts the server again on what is left.
/// </summary>
public sealed class ApplyFailureTests : IClassFixture<SwitchDatabase>, IAsyncLifetime
{
    private const string Stored = "000002.json";
    private const string Activated = "active";
    private readonly ApplyRig _rig = new();
    private string _red = "";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _rig.DisposeAsync();

    private async Task StartAsync()
    {
        _red = _rig.Red();
        _rig.Stored(_red);
        await _rig.StartAsync();
    }

    private void At(string file, Action then) =>
        _rig.OnFlush = flushed =>
        {
            if (flushed == file)
            {
                then();
            }
        };

    /// <summary>The disk of the last flush works again, and the same command works: nothing of the failure is in the way.</summary>
    private async Task RepeatedAsync(long number)
    {
        _rig.OnFlush = null;
        var again = await _rig.ApplyAsync(_rig.Blue(), 1);
        Assert.Equal((ChangeOutcome.Active, number, 1L), (again.Outcome, again.Revision, again.Replaced));
        Assert.Null(_rig.Desk.NeedsRestart);
        Assert.Equal(number, await _rig.StartAgainAsync());
    }

    [Theory]
    [InlineData("full", "the disk is full")]
    [InlineData("forbidden", "no permission")]
    [InlineData("broken", "the file cannot be written")]
    public async Task A_revision_that_may_not_be_on_the_disk_is_not_made_active(string disk, string reason)
    {
        await StartAsync();
        At(Stored, () => throw Failure(disk));

        var answer = await _rig.ApplyAsync(_rig.Blue(), 1);

        Assert.Equal((ChangeOutcome.NotStored, 1L, reason), (answer.Outcome, answer.ComparedWith, answer.Reason));
        Assert.Equal(new ActiveRevision(1, false), _rig.Active);
        Assert.Null(_rig.Desk.NeedsRestart);
        await RepeatedAsync(3); // number 2 is used up
    }

    /// <summary>No hook: the folder itself refuses the first file.</summary>
    [Fact]
    public async Task A_folder_that_refuses_the_first_file_leaves_nothing_behind()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "Needs modes that count.");
        await StartAsync();
        RevisionFolder.SetMode(_rig.Folder.File("revisions"), writable: false);
        var files = _rig.Files();

        var answer = await _rig.ApplyAsync(_rig.Blue(), 1);

        Assert.Equal((ChangeOutcome.NotStored, "no permission"), (answer.Outcome, answer.Reason));
        Assert.Equal(files, _rig.Files());
        RevisionFolder.SetMode(_rig.Folder.File("revisions"), writable: true);
        await RepeatedAsync(2);
    }

    [Fact]
    public async Task A_revision_that_cannot_be_made_active_is_stored_and_the_old_one_stays()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "Needs modes that count.");
        await StartAsync();
        At(Stored, () => RevisionFolder.SetMode(_rig.Folder.Path, writable: false)); // no new file beside 'active'

        var answer = await _rig.ApplyAsync(_rig.Blue(), 1);

        Assert.Equal((ChangeOutcome.NotActivated, 1L, 2L), (answer.Outcome, answer.ComparedWith, answer.Revision));
        Assert.Equal("no permission", answer.Reason);
        Assert.Equal(new ActiveRevision(1, false), _rig.Active);
        Assert.Null(_rig.Desk.NeedsRestart);
        RevisionFolder.SetMode(_rig.Folder.Path, writable: true);
        await RepeatedAsync(3);
    }

    /// <summary>
    /// The pointer has been replaced, so the server follows it. The writer turns the usual errors of the disk into a
    /// warning; anything else that it throws at this place must end in the same way.
    /// </summary>
    [Theory]
    [InlineData("full")]
    [InlineData("forbidden")]
    [InlineData("unforeseen")]
    public async Task A_pointer_that_is_replaced_but_may_not_be_on_the_disk_is_served_with_a_warning(string disk)
    {
        await StartAsync();
        At(Activated, () => throw Failure(disk));

        var answer = await _rig.ApplyAsync(_rig.Blue(), 1);

        Assert.Equal((ChangeOutcome.Active, 2L, 1L), (answer.Outcome, answer.Revision, answer.Replaced));
        Assert.True(answer.FlushFailed);
        Assert.Null(_rig.Desk.NeedsRestart);
        Assert.Equal(2, await _rig.StartAgainAsync());
    }

    /// <summary>The lock did not stop somebody else. The server never guesses which of the two is right.</summary>
    [Theory]
    [InlineData(Stored)]
    [InlineData(Activated)]
    public async Task A_second_writer_stops_the_switch_and_every_further_change_until_a_restart(string moment)
    {
        await StartAsync();
        At(moment, () =>
        {
            _rig.Folder.WriteRevision(7, 1, Recoloured(_red));
            _rig.Folder.Write("active", "7\n");
        });

        var answer = await _rig.ApplyAsync(_rig.Blue(), 1);

        Assert.Equal((ChangeOutcome.TwoWriters, 1L, 2L), (answer.Outcome, answer.ComparedWith, answer.Revision));
        Assert.Equal((7L, (1L, 7L)), (answer.ActiveNow, _rig.Desk.NeedsRestart));
        Assert.Equal("""{"served":1,"active":7}""", _rig.NeedsRestart());
        _rig.OnFlush = null;
        await RefusedAsync(7);
        Assert.Equal(7, await _rig.StartAgainAsync());
        Assert.Equal("null", _rig.NeedsRestart());
        Assert.Equal(ChangeOutcome.Active, (await _rig.ApplyAsync(_rig.Blue(), 7)).Outcome);
    }

    [Fact]
    public async Task A_switch_that_fails_leaves_the_old_configuration_and_asks_for_a_restart()
    {
        await StartAsync();
        // From here on the configurations refuse a switch, as they do while the server ends.
        At(Activated, () => _rig.All.StopAsync(CancellationToken.None).Wait(Limit, CancellationToken.None));

        var answer = await _rig.ApplyAsync(_rig.Blue(), 1);

        Assert.Equal((ChangeOutcome.NotSwitched, 1L, 2L), (answer.Outcome, answer.ComparedWith, answer.Revision));
        Assert.Equal((1L, 2L), _rig.Desk.NeedsRestart);
        await RefusedAsync(2);
        Assert.Equal(2, await _rig.StartAgainAsync());
        Assert.Null(_rig.Desk.NeedsRestart);
        Assert.Equal(ChangeOutcome.Active, (await _rig.RollbackAsync(1)).Outcome);
    }

    /// <summary>Every command looks at the directory again, so a pointer that fits again ends the refusal.</summary>
    [Fact]
    public async Task A_pointer_that_somebody_puts_back_ends_the_refusals()
    {
        await StartAsync();
        _rig.Folder.WriteRevision(2, 1, Recoloured(_red));
        _rig.Folder.Write("active", "2\n");
        Assert.Null(_rig.Desk.NeedsRestart);
        await RefusedAsync(2);
        Assert.Equal((1L, 2L), _rig.Desk.NeedsRestart);

        _rig.Folder.Write("active", "1\n");

        Assert.Equal(ChangeOutcome.Same, (await _rig.ApplyAsync(_red, 1)).Outcome);
        Assert.Null(_rig.Desk.NeedsRestart);
    }

    /// <summary>
    /// The pointer changes while the tables are asked: the check of the base is made again when the revision is stored.
    /// </summary>
    [Theory]
    [InlineData("2\n", nameof(ChangeOutcome.NeedsRestart))]
    [InlineData("x", nameof(ChangeOutcome.PointerDamaged))]
    public async Task A_pointer_that_moves_during_the_compile_stops_the_revision_before_it_is_stored(
        string active,
        string outcome
    )
    {
        await StartAsync();
        _rig.Folder.WriteRevision(2, 1, Recoloured(_red));
        var stored = _rig.Files();
        _rig.Proxy.Freeze();

        var answer = await _rig.ApplyAsync(_rig.Blue(), 1, () =>
        {
            Assert.True(SpinWait.SpinUntil(() => _rig.Proxy.Accepted > 0, Limit), "No table is asked.");
            _rig.Folder.Write("active", active);
            _rig.Proxy.Thaw();
        });

        Assert.Equal((outcome, 1L), ($"{answer.Outcome}", answer.ComparedWith));
        Assert.Equal(stored, _rig.Files());
        _rig.Folder.Write("active", "1\n");
        await RepeatedAsync(3);
    }

    /// <summary>The pointer was replaced, and nobody can say with what. Nothing is served on a guess.</summary>
    [Fact]
    public async Task A_pointer_that_cannot_be_read_after_the_write_stops_the_switch()
    {
        await StartAsync();
        FileStream? held = null;
        At(Activated, () => held = Unreadable("active"));

        var answer = await _rig.ApplyAsync(_rig.Blue(), 1);
        held!.Dispose();

        Assert.Equal((ChangeOutcome.TwoWriters, 1L, 2L), (answer.Outcome, answer.ComparedWith, answer.Revision));
        Assert.Equal((null, (1L, null)), (answer.ActiveNow, _rig.Desk.NeedsRestart));
        Assert.Equal("""{"served":1,"active":null}""", _rig.NeedsRestart());
        _rig.OnFlush = null;
        await RefusedAsync(2);
        Assert.Equal(2, await _rig.StartAgainAsync());
    }

    /// <summary>A restart would take all maps away now, and a rollback repairs it without one.</summary>
    [Theory]
    [InlineData(Stored, false)]
    [InlineData(Activated, false)]
    [InlineData(Activated, true)]
    public async Task A_pointer_that_somebody_breaks_during_an_apply_is_repaired_by_a_rollback(
        string moment,
        bool isGone
    )
    {
        await StartAsync();
        At(moment, () =>
        {
            File.Delete(_rig.Folder.File("active"));
            if (!isGone)
            {
                _rig.Folder.Write("active", "x");
            }
        });

        var answer = await _rig.ApplyAsync(_rig.Blue(), 1);

        Assert.Equal((ChangeOutcome.TwoWriters, null), (answer.Outcome, answer.ActiveNow));
        Assert.Equal((1L, 2L), (answer.ComparedWith, answer.Revision));
        Assert.Equal("""{"served":1,"active":null}""", _rig.NeedsRestart());
        _rig.OnFlush = null;
        Assert.Equal(ChangeOutcome.PointerDamaged, (await _rig.ApplyAsync(_rig.Blue(), 1)).Outcome);
        Assert.Equal(ChangeOutcome.Active, (await _rig.RollbackAsync(1)).Outcome);
        Assert.Equal("null", _rig.NeedsRestart());
        Assert.Equal(3, await _rig.StartAgainAsync());
    }

    /// <summary>Every open fails while another handle shares nothing, on each system, as with a broken disk.</summary>
    private FileStream Unreadable(string file) =>
        new(_rig.Folder.File(file), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    /// <summary>With a folder nothing can be repaired, and what cannot be read is no damage.</summary>
    [Fact]
    public async Task A_pointer_that_cannot_be_used_is_an_answer_and_asks_no_table()
    {
        await StartAsync();
        var pointer = _rig.Folder.File("active");

        foreach (var file in new[] { "active", RevisionFolder.Yaml(1) })
        {
            using var held = Unreadable(file);
            // Not through the checks of the rig, which read the same files.
            foreach (
                var answer in new[]
                {
                    await _rig.Desk.ApplyAsync(_rig.Blue(), 1, Ct),
                    await _rig.Desk.RollbackAsync(1, Ct),
                }
            )
            {
                Assert.Equal((ChangeOutcome.StoreUnreadable, 1L), (answer.Outcome, answer.ComparedWith));
                Assert.Equal((null, "the disk gave an error"), (answer.ContentOf, answer.Reason));
                _rig.Shown(answer);
            }
        }
        Assert.Contains(_rig.Log.Lines, l => l.Error is IOException);
        File.Delete(pointer);
        Assert.Equal(ChangeOutcome.PointerDamaged, (await _rig.ApplyAsync(_rig.Blue(), 1)).Outcome);
        Assert.Equal(ChangeOutcome.PointerDamaged, (await _rig.ApplyAsync(_red, 1)).Outcome); // not Same
        Directory.CreateDirectory(pointer);
        Assert.Equal(ChangeOutcome.PointerIsFolder, (await _rig.ApplyAsync(_rig.Blue(), 1)).Outcome);
        Assert.Equal(ChangeOutcome.PointerIsFolder, (await _rig.RollbackAsync(1)).Outcome);
        Assert.Equal(0, _rig.Proxy.Accepted);

        Directory.Delete(pointer);
        Assert.Equal(ChangeOutcome.Active, (await _rig.RollbackAsync(1)).Outcome);
        Assert.Equal(2, await _rig.StartAgainAsync());
    }

    /// <summary>All three commands refuse, and no database is asked.</summary>
    private async Task RefusedAsync(long active)
    {
        var asked = _rig.Proxy.Accepted;
        ChangeAnswer[] answers =
        [
            await _rig.ApplyAsync(_rig.Blue(), 1),
            await _rig.ApplyAsync(_rig.Blue(), active),
            await _rig.RollbackAsync(1),
            await _rig.CheckedAsync(ct => _rig.Desk.PlanAsync(_rig.Blue(), ct)),
        ];
        Assert.All(answers, a =>
            Assert.Equal((ChangeOutcome.NeedsRestart, 1L, active), (a.Outcome, a.ComparedWith, a.Revision))
        );
        Assert.Equal(asked, _rig.Proxy.Accepted);
    }

    private static Exception Failure(string disk) =>
        disk switch
        {
            "full" => new IOException("full", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28),
            "forbidden" => new UnauthorizedAccessException(),
            "broken" => new IOException("broken"),
            _ => new InvalidOperationException("unforeseen"),
        };
}
