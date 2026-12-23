using System.Text.Json;
using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Mapvolt.Sources.PostGis.Tests;
using static Mapvolt.Host.Tests.ApplyRig;

namespace Mapvolt.Host.Tests;

/// <summary>
/// <c>rollback</c> in a running server, without the socket: also as the repair of a directory that says nothing usable. What
/// is true after every change is checked in <see cref="ApplyRig.CheckedAsync"/>.
/// </summary>
public sealed class RollbackTests : IClassFixture<SwitchDatabase>, IAsyncLifetime
{
    private readonly ApplyRig _rig = new();

    /// <summary>The database of the layer <c>wells</c>, if a test uses <see cref="Two"/>.</summary>
    private readonly StallingProxy _land = new(Direct);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _rig.DisposeAsync();
        _land.Dispose();
    }

    /// <summary>Two sources: <c>places</c> of the first works, <c>wells</c> is the layer of a database that goes away.</summary>
    private string Two(string colour = "#c01010") => $$"""
        version: 1
        sources:
          city: { type: postgis, connection: "file:{{_rig.Connection("city", Direct)}}" }
          land: { type: postgis, connection: "file:{{_rig.Connection("land", _land.ConnectionString)}}" }
        layers:
          places:
            source: city
            table: switch_tests_a.places
            styles: { default: { rules: [ { fill: "{{colour}}" } ] } }
          wells: { source: land, table: switch_tests_b.places }
        """;

    [Fact]
    public async Task The_content_of_an_old_revision_becomes_a_new_one_and_gives_the_same_map()
    {
        var red = _rig.Red();
        _rig.Stored(red);
        await _rig.StartAsync();
        var first = await _rig.MapsAsync();
        await _rig.ApplyAsync(_rig.Blue(), 1);
        Assert.NotEqual(first, await _rig.MapsAsync());

        var answer = await _rig.RollbackAsync(1);

        Assert.Equal((ChangeOutcome.Active, 2L, 3L), (answer.Outcome, answer.ComparedWith, answer.Revision));
        Assert.Equal((2L, 1L), (answer.Replaced, answer.ContentOf));
        Assert.Contains("Schema a", answer.Changes, StringComparison.Ordinal);
        Assert.NotNull(answer.Losses);
        Assert.True(answer.HeldPasswords.IsEmpty);
        Assert.Equal(first, await _rig.MapsAsync());
        Assert.Equal(red, _rig.Folder.Read(3).Text);
        Assert.Equal(3, await _rig.StartAgainAsync());
        Assert.Equal(first, await _rig.MapsAsync());
        Assert.Equal(2, (await _rig.RollbackAsync(2)).ContentOf); // forward again
    }

    [Fact]
    public async Task A_revision_that_says_the_same_is_not_stored_again()
    {
        var red = _rig.Red();
        _rig.Stored("# older\n" + red, Recoloured(red), red);
        await _rig.StartAsync();
        _rig.Connection("a", _rig.Proxy.ConnectionString);

        foreach (var number in new[] { 3, 1 })
        {
            var answer = await _rig.RollbackAsync(number);

            Assert.Equal((ChangeOutcome.Same, 3L, number), (answer.Outcome, answer.Revision, answer.ContentOf));
            Assert.Equal("city_a", Assert.Single(answer.NewConnections));
        }
        Assert.Equal(0, _rig.Proxy.Accepted);
    }

    [Fact]
    public async Task A_revision_that_cannot_be_served_is_refused_and_the_active_one_stays()
    {
        var red = _rig.Red();
        _rig.Stored(
            "version: 2\n",
            red.Replace("switch_tests_a.places", "switch_tests_a.lost", StringComparison.Ordinal),
            "damaged below",
            red
        );
        _rig.Folder.Write(RevisionFolder.Yaml(3), "changed");
        await _rig.StartAsync();

        foreach (var number in new[] { 99, 0, -1, long.MaxValue })
        {
            Assert.Equal(ChangeOutcome.NotFound, (await _rig.RollbackAsync(number)).Outcome);
        }
        var newer = await _rig.RollbackAsync(1);
        Assert.Equal((ChangeOutcome.RevisionUnreadable, 1), (newer.Outcome, newer.Errors.Length));
        Assert.StartsWith("Revision 1 has 1 error", newer.Reason, StringComparison.Ordinal);
        var lost = await _rig.RollbackAsync(2);
        Assert.Equal((ChangeOutcome.Invalid, null), (lost.Outcome, lost.Reason));
        Assert.Contains("switch_tests_a.lost", Assert.Single(lost.Errors).Message, StringComparison.Ordinal);
        var damaged = await _rig.RollbackAsync(3);
        Assert.Equal((ChangeOutcome.RevisionUnreadable, true), (damaged.Outcome, damaged.Errors.IsEmpty));
        Assert.Contains("does not match the hash", damaged.Reason, StringComparison.Ordinal);

        Assert.Equal(4, await _rig.StartAgainAsync());
    }

    /// <summary>What is known about the tables may belong to another database than the one that is silent now.</summary>
    [Fact]
    public async Task A_new_connection_to_a_silent_database_stops_a_rollback_while_a_revision_is_served()
    {
        var red = _rig.Red();
        _rig.Stored(Recoloured(red), red);
        await _rig.StartAsync();
        _rig.Connection("a", "Host=127.0.0.1;Port=1;Username=nobody;Database=none");

        var answer = await _rig.RollbackAsync(1);

        Assert.Equal((ChangeOutcome.Invalid, "city_a"), (answer.Outcome, Assert.Single(answer.Sources)));
        Assert.True(answer.Errors.IsEmpty);
    }

    /// <summary>It is stored already, and a refusal would stop a repair. But somebody has to change the password.</summary>
    [Fact]
    public async Task A_revision_with_a_password_is_taken_and_its_lines_are_named()
    {
        var red = _rig.Red();
        _rig.Stored($"# {Secret}\n{Recoloured(red)}\n# {Secret}\n", red);
        _rig.Connection("a", $"{Direct};SSL Password={Secret}");
        await _rig.StartAsync();

        var answer = await _rig.RollbackAsync(1);

        Assert.Equal(ChangeOutcome.Active, answer.Outcome);
        Assert.Equal([1, red.Split('\n').Length + 2], answer.HeldPasswords.Select(h => h.Line));
        Assert.All(answer.HeldPasswords, h => Assert.Equal("city_a", h.Source));
    }

    /// <summary>
    /// The directory does not say what is live, and one of two databases is down. The way out is always a rollback, also to
    /// the very revision that is served, and never an apply. There is nothing to go back to afterwards.
    /// </summary>
    [Theory]
    [InlineData("damaged")]
    [InlineData("missing")]
    [InlineData("a changed revision")]
    [InlineData("another revision with errors")]
    [InlineData("damaged", true)]
    [InlineData("missing", true)]
    [InlineData("a changed revision", true)]
    [InlineData("another revision with errors", true)]
    public async Task A_rollback_repairs_a_directory_while_a_database_is_down(string what, bool fromTheStart = false)
    {
        _rig.Stored(Two(Green), Two());
        var next = Two("#303030");
        if (fromTheStart)
        {
            Damage(what);
            _land.Dispose();
        }
        await _rig.StartAsync();
        if (!fromTheStart)
        {
            Assert.Equal(2, _rig.All.Current!.Layers.Count);
            Damage(what);
            _land.Dispose();
        }
        long? served = fromTheStart ? null : 2;
        Assert.Equal(served, _rig.Served);
        var refused = await _rig.ApplyAsync(next, 2);
        var isPointer = what is "damaged" or "missing";
        Assert.Equal(isPointer ? ChangeOutcome.PointerDamaged : ChangeOutcome.ActiveUnreadable, refused.Outcome);

        var answer = await _rig.RollbackAsync(what == "a changed revision" ? 1 : 2);

        Assert.Equal((ChangeOutcome.Active, served), (answer.Outcome, answer.ComparedWith));
        Assert.Null(answer.Replaced);
        Assert.Equal(fromTheStart, answer.Changes is null);
        if (fromTheStart)
        {
            Assert.Null(answer.Losses);
            Assert.Equal(1, answer.LayersOff);
            Assert.Equal("wells", Assert.Single(_rig.All.Current!.Unavailable).Definition.Name);
        }
        Assert.Null(_rig.Desk.NeedsRestart);
        Assert.Equal(answer.Revision, await _rig.StartAgainAsync());
        Assert.Equal(ChangeOutcome.Active, (await _rig.ApplyAsync(next, answer.Revision)).Outcome);
    }

    private void Damage(string what)
    {
        switch (what)
        {
            case "damaged":
                _rig.Folder.Write("active", "x");
                break;
            case "missing":
                File.Delete(_rig.Folder.File("active"));
                break;
            case "a changed revision":
                _rig.Folder.Write(RevisionFolder.Yaml(2), "changed");
                break;
            default:
                _rig.Folder.WriteRevision(3, 2, "version: 2\n");
                _rig.Folder.Write("active", "3\n");
                break;
        }
    }

    /// <summary>With one revision a pointer that is gone looks like a new directory. The server knows better.</summary>
    [Fact]
    public async Task The_only_revision_can_be_made_active_again_after_its_pointer_was_lost()
    {
        _rig.Stored(_rig.Red());
        await _rig.StartAsync();
        File.Delete(_rig.Folder.File("active"));
        _rig.Connection("a", _rig.Proxy.ConnectionString);

        var answer = await _rig.RollbackAsync(1);

        Assert.Equal((ChangeOutcome.Active, 2L, null), (answer.Outcome, answer.Revision, answer.Replaced));
        Assert.Equal(1, answer.ContentOf);
        Assert.Equal(_rig.Proxy.ConnectionString, _rig.All.Active.Connections["city_a"]); // so none waits for a restart
        Assert.Equal(2, await _rig.StartAgainAsync());
    }

    /// <summary>The server serves nothing, so another revision would be a surprise after the restart.</summary>
    [Fact]
    public async Task A_directory_that_was_repaired_by_hand_needs_a_restart_and_no_rollback()
    {
        _rig.Stored(Recoloured(_rig.Red()), _rig.Red());
        _rig.Folder.Write("active", "x");
        await _rig.StartAsync();
        Assert.Equal("null", _rig.NeedsRestart());
        _rig.Folder.Write("active", "2\n");

        var answer = await _rig.RollbackAsync(1);

        Assert.Equal((ChangeOutcome.NeedsRestart, null, 2L), (answer.Outcome, answer.ComparedWith, answer.Revision));
        Assert.Equal((null, 2L), _rig.Desk.NeedsRestart);
        Assert.Equal("""{"served":null,"active":2}""", _rig.NeedsRestart());
        Assert.Equal(2, await _rig.StartAgainAsync());
    }

    [Fact]
    public async Task A_stored_revision_that_was_never_active_can_be_the_first_one()
    {
        _rig.Folder.WriteRevision(1, null, _rig.Red());
        await _rig.StartAsync();
        Assert.Null(_rig.Served);

        var answer = await _rig.RollbackAsync(1);

        Assert.Equal((ChangeOutcome.Active, 2L, null), (answer.Outcome, answer.Revision, answer.ComparedWith));
        Assert.Equal((null, null, 0), (answer.Changes, answer.Losses, answer.LayersOff));
        Assert.Equal(2, await _rig.StartAgainAsync());
    }

    /// <summary>The layers that were off come back by themselves: the loop of the new configuration asks them again.</summary>
    [Fact]
    public async Task A_layer_that_was_off_after_a_repair_is_drawn_when_its_database_answers()
    {
        _rig.Stored(Two() + "\nlimits: { deadline: 1s }\n");
        _rig.Folder.Write("active", "x");
        _land.Freeze();
        await _rig.StartAsync();

        var answer = await _rig.RollbackAsync(1);
        Assert.Equal((ChangeOutcome.Active, 1), (answer.Outcome, answer.LayersOff));

        _land.Thaw();
        await SwitchHost.UntilAsync(
            () => Task.FromResult(_rig.All.Current!.Layers.ContainsKey("wells")),
            "wells is on"
        );
        Assert.Equal(2, _rig.Served);
    }

    [Fact]
    public async Task A_revision_that_the_server_may_not_read_is_an_answer_and_no_error()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "Needs modes that count.");
        _rig.Stored(Recoloured(_rig.Red()), _rig.Red());
        await _rig.StartAsync();
        _rig.Folder.SetReadable(RevisionFolder.Yaml(1), readable: false);

        var rollback = await _rig.Desk.RollbackAsync(1, Ct);
        var stale = await _rig.Desk.ApplyAsync(_rig.Blue(), 1, Ct);

        // The file may be whole, so this is not the outcome that sends the operator to a backup.
        Assert.Equal((ChangeOutcome.StoreUnreadable, 1L), (rollback.Outcome, rollback.ContentOf));
        Assert.Equal((2L, "no permission"), (rollback.ComparedWith, rollback.Reason));
        Assert.Equal((ChangeOutcome.StaleBase, null), (stale.Outcome, stale.SinceBase));
        Assert.DoesNotContain(_rig.Folder.Path, JsonSerializer.Serialize(rollback), StringComparison.Ordinal);
        Assert.Equal((2L, new ActiveRevision(2, false)), (_rig.Served, _rig.Active));
        _rig.Folder.SetReadable(RevisionFolder.Yaml(1), readable: true);
        Assert.Equal(ChangeOutcome.Active, (await _rig.RollbackAsync(1)).Outcome);
    }
}
