using System.Text.Json;
using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Mapvolt.Sources.PostGis.Tests;
using static Mapvolt.Host.Tests.ApplyRig;

namespace Mapvolt.Host.Tests;

/// <summary>
/// <c>apply</c> in a running server, without the socket: what it changes, and what it refuses. What is true after every
/// change is checked in <see cref="ApplyRig.CheckedAsync"/>.
/// </summary>
public sealed class ApplyTests : IClassFixture<SwitchDatabase>, IAsyncLifetime
{
    private readonly ApplyRig _rig = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _rig.DisposeAsync();

    [Fact]
    public async Task The_first_revision_and_the_next_one_are_served_and_stay_after_a_restart()
    {
        await _rig.StartAsync();
        var red = _rig.Red();

        var first = await _rig.ApplyAsync(red, null);

        Assert.Equal((ChangeOutcome.Active, null, 1L), (first.Outcome, first.ComparedWith, first.Revision));
        Assert.Equal((null, null, null), (first.Replaced, first.ContentOf, first.Losses));
        Assert.Contains("+ places", first.Changes, StringComparison.Ordinal);
        Assert.Equal(red, _rig.Folder.Read(1).Text);
        var before = await _rig.MapsAsync();

        var second = await _rig.ApplyAsync(Recoloured(red), 1);

        Assert.Equal((ChangeOutcome.Active, 1L, 2L), (second.Outcome, second.ComparedWith, second.Revision));
        Assert.Equal((1L, null, false), (second.Replaced, second.ContentOf, second.FlushFailed));
        Assert.Contains(Green, second.Changes, StringComparison.Ordinal);
        Assert.NotNull(second.Losses);
        Assert.Equal(0, second.LayersOff);
        Assert.Equal(1, _rig.Folder.Read(2).Facts.Parent);
        var after = await _rig.MapsAsync();
        Assert.NotEqual(before, after);

        Assert.Equal(2, await _rig.StartAgainAsync());
        Assert.Equal(after, await _rig.MapsAsync());
    }

    /// <summary>What <c>plan</c> said is what <c>apply</c> does: the same changes, losses and warnings, or the same errors.</summary>
    [Fact]
    public async Task Apply_says_what_plan_said()
    {
        _rig.Stored(_rig.Red());
        await _rig.StartAsync();
        var good = _rig.Blue();
        string[] texts =
        [
            "",
            "version: 2\n",
            "version: 1\nlayers: [",
            "version: 1\nserver: { titel: x, colour: y }\n",
            good.Replace("source: city_b", "source: city_c", StringComparison.Ordinal),
            good.Replace("switch_tests_b.places", "switch_tests_b.lost", StringComparison.Ordinal),
            good, // the last one, because it changes what is compared
        ];
        foreach (var text in texts)
        {
            var planned = await _rig.CheckedAsync(ct => _rig.Desk.PlanAsync(text, ct));

            var applied = await _rig.ApplyAsync(text, 1);

            Assert.Equal(text == good ? ChangeOutcome.Active : ChangeOutcome.Invalid, applied.Outcome);
            var expected = planned with
            {
                Outcome = applied.Outcome,
                Revision = applied.Revision,
                Replaced = applied.Replaced,
            };
            Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(applied));
        }
        Assert.Equal(2, await _rig.StartAgainAsync());
    }

    [Fact]
    public async Task A_base_is_asked_for_and_must_be_the_active_revision()
    {
        var red = _rig.Red();
        _rig.Stored(
            red.Replace("Schema a", $"Old {Secret}", StringComparison.Ordinal),
            Recoloured(red).Replace("Schema a", "Middle", StringComparison.Ordinal),
            red
        );
        _rig.Connection("a", $"{Direct};SSL Password={Secret}");
        await _rig.StartAsync();
        _rig.Folder.WriteRevision(9, 3, red); // stored and never active

        foreach (var text in new[] { _rig.Blue(), "no document", red }) // before the document is read
        {
            Assert.Equal(ChangeOutcome.NoBase, await OutcomeAsync(text, null));
            Assert.Equal(ChangeOutcome.UnknownBase, await OutcomeAsync(text, 99));
        }
        var stale = await _rig.ApplyAsync(_rig.Blue(), 2);
        Assert.Equal((ChangeOutcome.StaleBase, 3L), (stale.Outcome, stale.ComparedWith));
        Assert.Contains("Middle", stale.SinceBase, StringComparison.Ordinal);
        Assert.Contains("#c01010", stale.SinceBase, StringComparison.Ordinal);
        Assert.Null(stale.Changes);
        var older = await _rig.ApplyAsync(_rig.Blue(), 1);
        Assert.Contains("Old ***", older.SinceBase, StringComparison.Ordinal);
        Assert.Equal(ChangeOutcome.StaleBase, await OutcomeAsync(_rig.Blue(), 9));
        Assert.Equal(0, _rig.Proxy.Accepted);

        // The number exists, but nothing can be compared with it.
        _rig.Folder.WriteRevision(2, 1, "version: 2\n");
        _rig.Folder.Write(RevisionFolder.Yaml(1), "changed");
        foreach (var number in new[] { 1, 2 })
        {
            var blind = await _rig.ApplyAsync(_rig.Blue(), number);
            Assert.Equal((ChangeOutcome.StaleBase, null), (blind.Outcome, blind.SinceBase));
        }
        Assert.Equal(ChangeOutcome.Active, await OutcomeAsync(_rig.Blue(), 3));
        Assert.Equal(10, _rig.Served); // never a number that is used
    }

    /// <summary>Nobody could tell that a word of such a revision is a password, so nothing of it is quoted.</summary>
    [Theory]
    [InlineData("a source that is gone")]
    [InlineData("a source with another file")]
    [InlineData("a file that is gone")]
    public async Task Nothing_is_said_about_a_base_whose_connections_are_not_all_known(string what)
    {
        var red = _rig.Red();
        var secret = _rig.Connection("old", $"{Direct};SSL Password={Secret}");
        var old = what switch
        {
            "a source that is gone" => SwitchHost.Document('b', secret),
            "a source with another file" => SwitchHost.Document('a', secret),
            _ => red,
        };
        _rig.Stored(old.Replace("title: \"Schema", $"title: \"Old {Secret}", StringComparison.Ordinal), red);
        if (what == "a file that is gone")
        {
            File.Delete(_rig.Folder.File("documents/a"));
            _rig.Map = null;
        }
        await _rig.StartAsync();

        var answer = await _rig.ApplyAsync(_rig.Blue(), 1);

        Assert.Equal((ChangeOutcome.StaleBase, 2L, null), (answer.Outcome, answer.ComparedWith, answer.SinceBase));
        Assert.Equal(0, _rig.Proxy.Accepted);
    }

    /// <summary>The operator reads after every change how much of the document nobody can see.</summary>
    [Fact]
    public async Task Layers_that_cannot_be_drawn_are_counted_after_every_change()
    {
        var text = _rig.Red() + "\n  gone: { source: city_a, table: switch_tests_a.gone }\n";
        _rig.Stored(text);
        await _rig.StartAsync();
        Assert.Equal("gone", Assert.Single(_rig.All.Current!.Unavailable).Definition.Name);

        Assert.Equal(ChangeOutcome.Same, (await _rig.ApplyAsync(text, 1)).Outcome); // the rig expects 0
        var title = await _rig.ApplyAsync(text.Replace("Schema a", "New", StringComparison.Ordinal), 1);
        Assert.Equal((ChangeOutcome.Active, 1), (title.Outcome, title.LayersOff));
        var back = await _rig.RollbackAsync(1);
        Assert.Equal((ChangeOutcome.Active, 1), (back.Outcome, back.LayersOff));
        var without = await _rig.ApplyAsync(_rig.Red(), 3);
        Assert.Equal((ChangeOutcome.Active, 0), (without.Outcome, without.LayersOff));
    }

    [Fact]
    public async Task A_base_without_an_active_revision_is_refused()
    {
        await _rig.StartAsync();

        Assert.Equal(ChangeOutcome.BaseWithoutActive, await OutcomeAsync(_rig.Blue(), 41));
        Assert.Equal(ChangeOutcome.BaseWithoutActive, await OutcomeAsync("no document", 41));

        Assert.Equal(0, _rig.Proxy.Accepted);
    }

    [Fact]
    public async Task The_same_document_is_not_stored_and_its_new_connection_is_named_but_not_tried()
    {
        var red = _rig.Red();
        _rig.Stored(red);
        await _rig.StartAsync();

        var same = await _rig.ApplyAsync("# a comment\n" + red, 1);
        Assert.Equal((ChangeOutcome.Same, 1L, null), (same.Outcome, same.Revision, same.ContentOf));
        Assert.True(same.NewConnections.IsEmpty);

        _rig.Connection("a", _rig.Proxy.ConnectionString);
        var moved = await _rig.ApplyAsync(red, 1);
        Assert.Equal((ChangeOutcome.Same, "city_a"), (moved.Outcome, Assert.Single(moved.NewConnections)));
        Assert.Equal(0, _rig.Proxy.Accepted);
        Assert.Equal(ChangeOutcome.NoBase, await OutcomeAsync(red, null)); // the base comes first
    }

    [Theory]
    [InlineData("the running configuration")]
    [InlineData("the new document")]
    [InlineData("the same document")]
    public async Task A_document_with_a_password_is_refused_before_anything_is_stored(string whose)
    {
        var red = _rig.Red();
        _rig.Stored(red);
        if (whose != "the new document")
        {
            _rig.Connection("a", $"{Direct};SSL Password={Secret}");
        }
        await _rig.StartAsync();
        var text = whose == "the same document" ? red : _rig.Blue();
        if (whose == "the new document")
        {
            _rig.Connection("b", $"{_rig.Proxy.ConnectionString};SSL Password={Secret}");
        }

        var answer = await _rig.ApplyAsync($"{text}\n# was: {Secret}\n", 1);

        Assert.Equal(ChangeOutcome.HoldsPassword, answer.Outcome);
        Assert.Equal(text.Split('\n').Length + 1, Assert.Single(answer.Errors).Line);
        Assert.Equal(whose == "the new document" ? "city_b" : "city_a", Assert.Single(answer.Sources));
        Assert.Equal(0, _rig.Proxy.Accepted);
        Assert.DoesNotContain(Directory.EnumerateFiles(_rig.Folder.File("revisions")), f =>
            File.ReadAllText(f).Contains(Secret, StringComparison.Ordinal)
        );
    }

    /// <summary>One of two databases is down. What does not need it can change, and a changed layer of it is named.</summary>
    [Fact]
    public async Task A_silent_source_stops_only_the_changes_that_need_it()
    {
        using var down = new StallingProxy(Direct);
        var text = $$"""
            version: 1
            sources:
              city: { type: postgis, connection: "file:{{_rig.Connection("city", Direct)}}" }
              land: { type: postgis, connection: "file:{{_rig.Connection("land", down.ConnectionString)}}" }
            layers:
              places:
                source: city
                table: switch_tests_a.places
                styles: { default: { rules: [ { fill: "#c01010" } ] } }
              wells: { source: land, table: switch_tests_b.places }
            """;
        _rig.Stored(text);
        await _rig.StartAsync();
        down.Dispose();

        var refused = await _rig.ApplyAsync(
            text.Replace("source: land, table", "source: land, key: [id], table", StringComparison.Ordinal),
            1
        );
        Assert.Equal(ChangeOutcome.Invalid, refused.Outcome);
        Assert.Contains("layers.wells", Assert.Single(refused.Errors).Message, StringComparison.Ordinal);

        var colour = await _rig.ApplyAsync(Recoloured(text), 1);
        Assert.Equal((ChangeOutcome.Active, "land"), (colour.Outcome, Assert.Single(colour.Sources)));
        Assert.Equal(0, colour.LayersOff);
        Assert.Contains("wells", _rig.All.Current!.Layers.Keys); // it keeps what is known about its table
    }

    [Fact]
    public async Task A_first_revision_with_a_silent_source_is_refused_with_the_words_of_the_source()
    {
        await _rig.StartAsync();
        var text = _rig.Blue();
        _rig.Connection("b", "Host=127.0.0.1;Port=1;Username=nobody;Database=none;Password=" + Secret);

        var answer = await _rig.ApplyAsync(text, null);

        Assert.Equal((ChangeOutcome.Invalid, true), (answer.Outcome, answer.Errors.IsEmpty));
        Assert.Contains("the database does not answer", answer.Reason, StringComparison.Ordinal);
        Assert.Equal(new ActiveRevision(null, false), _rig.Active);
    }

    [Fact]
    public async Task Another_change_uses_the_new_content_of_the_file_of_a_connection_unless_it_is_silent()
    {
        var red = _rig.Red();
        _rig.Stored(red);
        await _rig.StartAsync();

        _rig.Connection("a", "Host=127.0.0.1;Port=1;Username=nobody;Database=none");
        var silent = await _rig.ApplyAsync(Recoloured(red), 1);
        Assert.Equal((ChangeOutcome.Invalid, "city_a"), (silent.Outcome, Assert.Single(silent.Sources)));
        Assert.True(silent.Errors.IsEmpty);

        _rig.Connection("a", _rig.Proxy.ConnectionString);
        var used = await _rig.ApplyAsync(Recoloured(red), 1);
        Assert.Equal((ChangeOutcome.Active, true), (used.Outcome, used.NewConnections.IsEmpty)); // only with Same
        Assert.Equal(_rig.Proxy.ConnectionString, _rig.All.Active.Connections["city_a"]);
        _rig.Proxy.Dispose();
        Assert.NotEqual(200, (await _rig.GetAsync(SwitchHost.Map)).Status); // the maps read through it
    }

    /// <summary>Both were compared with the same revision, so only one of them can be right.</summary>
    [Fact]
    public async Task Of_two_applies_at_once_exactly_one_becomes_active()
    {
        const int Rounds = 50;
        var red = _rig.Red();
        _rig.Stored(red);
        await _rig.StartAsync();
        var outcomes = new List<ChangeOutcome>();
        for (var round = 1; round <= Rounds; round++)
        {
            using var start = new Barrier(2);
            var both = await Task.WhenAll(ApplyAsync("one"), ApplyAsync("two")).WaitAsync(Limit, Ct);

            var active = Assert.Single(both, a => a.Outcome == ChangeOutcome.Active);
            Assert.Equal((round + 1L, round), (active.Revision, active.Replaced));
            Assert.Equal(new ActiveRevision(round + 1, false), _rig.Active);
            outcomes.AddRange(both.Select(a => a.Outcome).Where(o => o != ChangeOutcome.Active));

            Task<ChangeAnswer> ApplyAsync(string which) =>
                Task.Run(
                    () =>
                    {
                        start.SignalAndWait(Limit, Ct);
                        var text = red.Replace("Schema a", $"Round {round}, {which}", StringComparison.Ordinal);
                        return _rig.Desk.ApplyAsync(text, round, Ct);
                    },
                    Ct
                );
        }
        Assert.All(outcomes, o => Assert.Contains(o, new[] { ChangeOutcome.Running, ChangeOutcome.StaleBase }));
        Assert.Equal(2 * (Rounds + 1), _rig.Files().Length); // the refused ones stored nothing
        Assert.Equal(Rounds, _rig.Told().Distinct().Count());
        Assert.Equal(Rounds, _rig.Told().Length);
        Assert.Equal(Rounds + 1, await _rig.StartAgainAsync());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<ChangeOutcome> OutcomeAsync(string text, long? number) =>
        (await _rig.ApplyAsync(text, number)).Outcome;
}
