using System.Text;
using Mapvolt.Config;
using Mapvolt.Sources.PostGis.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static Mapvolt.Host.Tests.ApplyRig;

namespace Mapvolt.Host.Tests;

/// <summary>
/// An <c>apply</c> that is held at one of its steps, and what happens then: the client leaves, the server stops, the time
/// is over, or somebody else wants to read. Until a revision is being stored everything can end it, and nothing after that.
/// </summary>
public sealed class ApplyStepTests : IClassFixture<SwitchDatabase>, IAsyncLifetime
{
    /// <summary>For what must not wait for a silent database: the driver holds such a connection for the deadline.</summary>
    private static readonly TimeSpan _soon = TimeSpan.FromSeconds(4);

    private readonly ApplyRig _rig = new();
    private readonly ManualResetEventSlim _goOn = new();
    private readonly TaskCompletionSource _oldRequest = new();
    private Task _inside = Task.CompletedTask;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _goOn.Set();
        _oldRequest.TrySetResult();
        await _inside;
        await _rig.DisposeAsync();
        _goOn.Dispose();
    }

    /// <summary>
    /// Revision 2 is served, and a request that began with revision 1 keeps that one open until the test ends the request.
    /// </summary>
    private async Task StartAsync(bool isSettled = true)
    {
        _rig.Stored(_rig.Red());
        await _rig.StartAsync();
        if (!isSettled)
        {
            _inside = _rig.All.Wrap(_ => _oldRequest.Task)(new DefaultHttpContext());
        }
        Assert.Equal(2, (await _rig.ApplyAsync(Recoloured(_rig.Red()), 1)).Revision);
    }

    /// <summary>Starts an apply of the other document on revision 2, and returns when it is held at this step.</summary>
    private async Task<Task<ChangeAnswer>> HeldAsync(string step, CancellationToken client)
    {
        await StartAsync(isSettled: step != "settling");
        using var there = new SemaphoreSlim(0);
        switch (step)
        {
            case "compiling":
                _rig.Proxy.Freeze();
                break;
            case "waiting for the directory":
                await _rig.Gate.WaitAsync(Ct);
                break;
            case "storing" or "activating":
                _rig.OnFlush = file =>
                {
                    if (file == (step == "storing" ? "000003.json" : "active"))
                    {
                        there.Release();
                        _goOn.Wait(Limit, CancellationToken.None);
                    }
                };
                break;
        }
        var text = _rig.Blue();
        var work = Task.Run(() => _rig.Desk.ApplyAsync(text, 2, client), CancellationToken.None);
        if (step is "storing" or "activating")
        {
            Assert.True(await there.WaitAsync(Limit, Ct), "The revision is not stored.");
        }
        else if (step != "settling")
        {
            await LoopRig.UntilAsync(() => _rig.Proxy.Accepted > 0, "a table is asked");
        }
        if (step == "waiting for the directory")
        {
            await QuietAsync();
        }
        await SilentRig.SettleAsync();
        Assert.False(work.IsCompleted, "The apply is not held.");
        return work;
    }

    private void Release(string step)
    {
        _goOn.Set();
        _oldRequest.TrySetResult();
        _rig.Proxy.Thaw();
        if (step == "waiting for the directory")
        {
            _rig.Gate.Release();
        }
    }

    /// <summary>Until the database has said nothing for a while: the compile has ended.</summary>
    private async Task QuietAsync()
    {
        for (long before = -1; before != _rig.Proxy.ServerBytes; )
        {
            before = _rig.Proxy.ServerBytes;
            await Task.Delay(150, Ct);
        }
    }

    private void NothingStored()
    {
        Assert.Equal(new ActiveRevision(2, false), _rig.Active);
        Assert.Equal(4, _rig.Files().Length);
        Assert.Equal(2, _rig.Served);
        Assert.Single(_rig.Told());
    }

    [Theory]
    [InlineData("settling")]
    [InlineData("compiling")]
    [InlineData("waiting for the directory")]
    public async Task A_client_that_leaves_before_the_revision_is_stored_leaves_nothing(string step)
    {
        using var client = new CancellationTokenSource();
        var work = await HeldAsync(step, client.Token);

        await client.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(_soon, Ct));
        NothingStored();
        Release(step);
        await NextIsActiveAsync(3); // the gate is free
    }

    [Fact]
    public async Task A_client_that_has_left_before_the_start_changes_nothing()
    {
        await StartAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _rig.Desk.ApplyAsync(_rig.Blue(), 2, new CancellationToken(canceled: true))
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _rig.Desk.RollbackAsync(1, new CancellationToken(canceled: true))
        );
        NothingStored();
        await NextIsActiveAsync(3);
    }

    /// <summary>
    /// The change is finished, and the log is the only one that is told. Without the line nobody would know about it.
    /// </summary>
    [Theory]
    [InlineData("storing")]
    [InlineData("activating")]
    public async Task A_client_that_leaves_later_does_not_stop_the_change(string step)
    {
        using var client = new CancellationTokenSource();
        var work = await HeldAsync(step, client.Token);

        await client.CancelAsync();
        await SilentRig.SettleAsync();
        Assert.False(work.IsCompleted);
        Release(step);

        await ActiveAsync(work);
        await NextIsActiveAsync(4);
    }

    [Theory]
    [InlineData("settling")]
    [InlineData("compiling")]
    [InlineData("waiting for the directory")]
    public async Task A_stop_of_the_server_ends_an_apply_that_has_not_stored_its_revision(string step)
    {
        var work = await HeldAsync(step, Ct);

        await _rig.Desk.StopAsync().WaitAsync(_soon, Ct);

        Assert.Equal(ChangeOutcome.Stopping, (await work.WaitAsync(_soon, Ct)).Outcome);
        NothingStored();
        Assert.Equal(ChangeOutcome.Stopping, (await _rig.Desk.ApplyAsync(_rig.Blue(), 2, Ct)).Outcome);
        Assert.Equal(ChangeOutcome.Stopping, (await _rig.Desk.RollbackAsync(1, Ct)).Outcome);
        NothingStored();
        Release(step);
        Assert.Equal(2, await _rig.StartAgainAsync());
    }

    [Theory]
    [InlineData("storing")]
    [InlineData("activating")]
    public async Task A_stop_of_the_server_waits_for_a_revision_that_is_being_stored(string step)
    {
        var work = await HeldAsync(step, Ct);

        var stop = _rig.Desk.StopAsync();
        await SilentRig.SettleAsync();
        Assert.False(stop.IsCompleted, "The stop does not wait for the change.");
        Release(step);

        await stop.WaitAsync(_soon, Ct);
        await ActiveAsync(work);
        Assert.Equal(3, await _rig.StartAgainAsync());
    }

    /// <summary>The two minutes are for the wait, the compile and the wait for the directory together.</summary>
    [Theory]
    [InlineData("settling", nameof(ChangeOutcome.NotSettled))]
    [InlineData("compiling", nameof(ChangeOutcome.TooSlow))]
    [InlineData("waiting for the directory", nameof(ChangeOutcome.TooSlow))]
    public async Task After_two_minutes_the_apply_ends_and_nothing_is_stored(string step, string outcome)
    {
        var work = await HeldAsync(step, Ct);

        _rig.Clock.Advance(ChangeDesk.Limit - TimeSpan.FromTicks(1));
        await SilentRig.SettleAsync();
        Assert.False(work.IsCompleted, "The apply ends too early.");
        _rig.Clock.Advance(TimeSpan.FromTicks(1));

        var answer = await work.WaitAsync(_soon, Ct);
        Assert.Equal((outcome, 2L), ($"{answer.Outcome}", answer.ComparedWith));
        NothingStored();
        Release(step);
        await NextIsActiveAsync(3);
    }

    [Fact]
    public async Task While_one_apply_runs_every_other_command_is_refused_at_once_and_the_lists_answer()
    {
        var work = await HeldAsync("compiling", Ct);
        var answers = _rig.App.Services.GetRequiredService<AdminAnswers>();

        Assert.Equal(ChangeOutcome.Running, (await _rig.Desk.RollbackAsync(1, Ct)).Outcome);
        Assert.Equal(ChangeOutcome.Running, (await _rig.Desk.ApplyAsync(_rig.Red(), null, Ct)).Outcome);
        var limit = TimeSpan.FromSeconds(1);
        Assert.Contains("\"number\":2", Text(await answers.HistoryAsync(Ct).WaitAsync(limit, Ct)), Exact);
        Assert.Equal(200, (await answers.ShowAsync(null, Ct).WaitAsync(limit, Ct)).Code);

        Release("compiling");
        await ActiveAsync(work);
    }

    /// <summary>Between the two files of a change a list would show a revision that was never active.</summary>
    [Theory]
    [InlineData("storing")]
    [InlineData("activating")]
    public async Task A_list_waits_for_a_revision_that_is_being_stored(string step)
    {
        var work = await HeldAsync(step, Ct);
        var list = _rig.App.Services.GetRequiredService<AdminAnswers>().HistoryAsync(Ct);
        await SilentRig.SettleAsync();
        Assert.False(list.IsCompleted, "The list shows half of a change.");

        Release(step);

        await ActiveAsync(work);
        var text = Text(await list.WaitAsync(_soon, Ct));
        Assert.Contains("\"number\":3", text, Exact);
        Assert.DoesNotContain("never active", text, Exact);
    }

    /// <summary>Never the connections of three: the next document opens none before the first configuration is closed.</summary>
    [Fact]
    public async Task An_apply_opens_no_connection_while_an_earlier_configuration_is_open()
    {
        var work = await HeldAsync("settling", Ct);
        Assert.Equal(0, _rig.Proxy.Accepted);

        Release("settling");

        await ActiveAsync(work);
        Assert.True(_rig.Proxy.Accepted > 0);
    }

    /// <summary>
    /// The first apply has ended, but the silent database still holds its connections. They count until they are closed.
    /// </summary>
    [Fact]
    public async Task The_next_command_waits_for_the_reads_of_an_apply_that_was_given_up()
    {
        using var client = new CancellationTokenSource();
        var given = await HeldAsync("compiling", client.Token);
        await client.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => given.WaitAsync(_soon, Ct));

        await NextWaitsAsync();
    }

    /// <summary>
    /// The client of a map has left, but the silent database still holds the connection of the replaced configuration.
    /// </summary>
    [Fact]
    public async Task An_apply_waits_for_a_cancelled_map_of_the_configuration_before_the_last_one()
    {
        _rig.Stored(_rig.Blue());
        await _rig.StartAsync();
        _rig.Proxy.FreezeWhenClientSends("switch_tests_b");
        using var client = new CancellationTokenSource();
        var map = _rig.LeavingAsync(SwitchHost.Map, client.Token);
        await _rig.Proxy.Frozen.WaitAsync(_soon, Ct);
        await client.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => map);
        Assert.Equal(ChangeOutcome.Active, (await _rig.ApplyAsync(_rig.Red(), 1)).Outcome);

        await NextWaitsAsync();
    }

    /// <summary>
    /// An apply that comes while the proxy is silent asks nothing of its own database. It goes on when the proxy speaks.
    /// </summary>
    private async Task NextWaitsAsync()
    {
        using var other = new StallingProxy(Direct);
        var text = SwitchHost.Document('b', _rig.Connection("c", other.ConnectionString));
        var next = _rig.Desk.ApplyAsync(text, 2, Ct);
        await Task.Delay(500, Ct);
        Assert.Equal((false, 0), (next.IsCompleted, other.Accepted));
        _rig.Proxy.Thaw();

        Assert.Equal(ChangeOutcome.Active, (await next.WaitAsync(_soon, Ct)).Outcome);
        Assert.Equal(3, _rig.Served);
        await _rig.MapsAsync();
    }

    private const StringComparison Exact = StringComparison.Ordinal;

    private static string Text(AdminAnswer answer) => Encoding.UTF8.GetString(answer.Body);

    private async Task ActiveAsync(Task<ChangeAnswer> work)
    {
        var answer = await work.WaitAsync(Limit, Ct);
        Assert.Equal((ChangeOutcome.Active, 3L, 2L), (answer.Outcome, answer.Revision, answer.Replaced));
        Assert.Equal((3L, new ActiveRevision(3, false)), (_rig.Served, _rig.Active));
        Assert.Equal(["Revision 2 is active.", "Revision 3 is active."], _rig.Told());
        await _rig.MapsAsync();
        _rig.OnFlush = null;
    }

    private async Task NextIsActiveAsync(long number)
    {
        var next = await _rig.ApplyAsync(Recoloured(_rig.Red(), "#a0a000"), number - 1);
        Assert.Equal((ChangeOutcome.Active, number), (next.Outcome, next.Revision));
    }
}
