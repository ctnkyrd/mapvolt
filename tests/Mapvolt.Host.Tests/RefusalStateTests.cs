using Mapvolt.Core;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The state of each source in <see cref="ServerState"/>: working, doubtful or refused. A map can only raise a doubt;
/// only a question that fails after a doubt refuses, and any answer ends the doubt or the refusal at once.
/// </summary>
public sealed class RefusalStateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServerState Ready()
    {
        var state = new ServerState();
        state.Activate(
            new Snapshot(1, "d", null!, [], [], System.Collections.Frozen.FrozenDictionary<string, CompiledLayer>.Empty)
        );
        return state;
    }

    private static ServerState Refused(string source = "city")
    {
        var state = Ready();
        state.SourceSilent(source);
        Assert.True(state.Refuse(source), "A failed question after a doubt did not refuse the source.");
        return state;
    }

    [Fact]
    public void A_source_is_not_refused_at_first_and_a_doubt_alone_does_not_refuse_it()
    {
        var state = Ready();
        Assert.False(state.IsRefused("city"));

        state.SourceSilent("city");

        Assert.False(state.IsRefused("city"));
    }

    [Fact]
    public void A_failed_question_after_a_doubt_refuses_the_source_and_the_state_names_it()
    {
        var state = Refused();

        Assert.True(state.IsRefused("city"));
        Assert.Equal(["city"], state.DownSources);
        Assert.Equal("degraded", state.Status);
        Assert.True(state.IsReady);
    }

    [Fact]
    public void A_refusal_belongs_to_one_source()
    {
        var state = Refused("city");

        Assert.False(state.IsRefused("land"));
        Assert.False(state.IsRefused("City"));
        state.SourceWorked("land");
        Assert.Equal(["city"], state.DownSources);
    }

    /// <summary>An answer to a map while the question runs wins over a failed question.</summary>
    [Fact]
    public void An_answer_after_the_doubt_keeps_a_failed_question_from_refusing()
    {
        var state = Ready();
        state.SourceSilent("city");
        state.SourceAnswered("city");

        Assert.False(state.Refuse("city"));
        Assert.False(state.IsRefused("city"));
        Assert.Equal("ready", state.Status);
    }

    [Fact]
    public void An_answer_ends_a_refusal_at_once()
    {
        var state = Refused();

        state.SourceAnswered("city");

        Assert.False(state.IsRefused("city"));
        Assert.Empty(state.DownSources);
        Assert.Equal("ready", state.Status);
    }

    [Fact]
    public async Task A_doubt_wakes_whoever_waits_for_one()
    {
        var state = Ready();
        var woke = state.UntilDoubtAsync(Ct);
        state.SourceAnswered("city");
        state.SourceWorked("city");
        Assert.False(woke.IsCompleted, "Something that is no doubt woke the loop.");

        state.SourceSilent("city");

        await woke.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task A_wait_for_a_doubt_ends_with_its_token()
    {
        var state = Ready();
        using var stop = new CancellationTokenSource();
        var woke = state.UntilDoubtAsync(stop.Token);

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => woke.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    /// <summary>lakes and roads of city, parks of land; roads could not be checked and is off.</summary>
    private static async Task<Snapshot> RoadsOffAsync()
    {
        await using var load = await LoadRig.StartAsync(LoopRig.Document, answer: l =>
            l.Name == "roads" ? LoopRig.Fails(ErrorKind.Busy) : LoopRig.Fits(l)
        );
        var snapshot = load.State.Current!;
        Assert.Equal(["roads"], snapshot.Unavailable.Select(l => l.Definition.Name));
        return snapshot;
    }

    /// <summary>A layer that is off and of a refused source is counted once.</summary>
    [Fact]
    public async Task The_layers_of_a_refused_source_count_as_unavailable_each_once()
    {
        var state = Ready();
        state.Activate(await RoadsOffAsync());
        Assert.Equal(1, state.UnavailableLayers);

        state.SourceSilent("city");
        state.Refuse("city");
        Assert.Equal(2, state.UnavailableLayers);
        state.SourceSilent("land");
        state.Refuse("land");
        Assert.Equal(3, state.UnavailableLayers);

        state.SourceAnswered("city");
        state.SourceAnswered("land");
        Assert.Equal(1, state.UnavailableLayers);
    }

    [Fact]
    public async Task The_ready_endpoint_names_a_refused_source_and_counts_its_layers()
    {
        await using var host = await RunningHost.StartAsync();
        var state = (ServerState)host.Services.GetService(typeof(ServerState))!;
        state.Activate(await RoadsOffAsync());

        state.SourceSilent("city");
        Assert.True(state.Refuse("city"));
        using var refused = await host.Client.GetAsync("/health/ready", Ct);
        state.SourceAnswered("city");
        using var back = await host.Client.GetAsync("/health/ready", Ct);

        Assert.Equal(System.Net.HttpStatusCode.OK, refused.StatusCode);
        Assert.Equal(
            """{"status":"degraded","sources":["city"],"unavailable_layers":2}""",
            await refused.Content.ReadAsStringAsync(Ct)
        );
        Assert.Equal("""{"status":"degraded","unavailable_layers":1}""", await back.Content.ReadAsStringAsync(Ct));
    }
}
