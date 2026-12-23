using Mapvolt.Config.Tests;
using static Mapvolt.Host.Tests.ApplyRig;

namespace Mapvolt.Host.Tests;

/// <summary>What a command says when somebody else has changed the directory, and how much it says at most.</summary>
public sealed class ApplyEdgeTests : IClassFixture<SwitchDatabase>, IAsyncLifetime
{
    private readonly ApplyRig _rig = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _rig.DisposeAsync();

    /// <summary>The next restart would take all maps away, so the status says it as soon as a command has seen it.</summary>
    [Fact]
    public async Task A_plan_that_finds_the_pointer_damaged_tells_the_status_until_it_fits_again()
    {
        _rig.Stored(_rig.Red());
        await _rig.StartAsync();

        _rig.Folder.Write("active", "x");
        Assert.Equal(ChangeOutcome.PointerDamaged, await PlanAsync());
        Assert.Equal("""{"served":1,"active":null}""", _rig.NeedsRestart());

        _rig.Folder.Write("active", "1\n");
        Assert.Equal(ChangeOutcome.Valid, await PlanAsync());
        Assert.Equal("null", _rig.NeedsRestart());
    }

    /// <summary>Then the status has the reason of the start, which says more.</summary>
    [Fact]
    public async Task What_the_start_could_not_read_is_not_told_twice()
    {
        _rig.Stored(_rig.Red());
        _rig.Folder.Write("active", "x");
        await _rig.StartAsync();

        Assert.Equal(ChangeOutcome.PointerDamaged, await PlanAsync());

        Assert.Equal("null", _rig.NeedsRestart());
    }

    /// <summary>
    /// The rollback was to repair a directory that somebody repairs by hand meanwhile. Nothing is wrong with it now, but it
    /// is not what the rollback was made for.
    /// </summary>
    [Fact]
    public async Task A_pointer_that_is_put_back_during_a_rollback_stops_it_before_it_is_stored()
    {
        _rig.Stored(_rig.Blue(), _rig.Red());
        await _rig.StartAsync();
        _rig.Folder.Write("active", "x");
        var files = _rig.Files();
        _rig.Proxy.Freeze();

        var answer = await _rig.RollbackAsync(1, () =>
        {
            Assert.True(SpinWait.SpinUntil(() => _rig.Proxy.Accepted > 0, Limit), "No table is asked.");
            _rig.Folder.Write("active", "2\n");
            _rig.Proxy.Thaw();
        });

        Assert.Equal((ChangeOutcome.ActiveMoved, 2L, null), (answer.Outcome, answer.ComparedWith, answer.Reason));
        Assert.Equal(files, _rig.Files());
        Assert.Equal("null", _rig.NeedsRestart());
        Assert.Equal(ChangeOutcome.Active, (await _rig.RollbackAsync(1)).Outcome); // the same command again
    }

    /// <summary>An answer that is too large for the client would look like a rollback that failed.</summary>
    [Fact]
    public async Task At_most_100_lines_with_a_password_are_named()
    {
        var red = _rig.Red();
        var lines = string.Concat(Enumerable.Repeat($"# {Secret}\n", 150));
        _rig.Stored(lines + Recoloured(red), red);
        _rig.Connection("a", $"{Direct};SSL Password={Secret}");
        await _rig.StartAsync();

        var answer = await _rig.RollbackAsync(1);

        Assert.Equal(ChangeOutcome.Active, answer.Outcome);
        Assert.Equal(Enumerable.Range(1, 100), answer.HeldPasswords.Select(h => h.Line));
    }

    private async Task<ChangeOutcome> PlanAsync() =>
        (await _rig.CheckedAsync(ct => _rig.Desk.PlanAsync(_rig.Blue(), ct))).Outcome;
}
