using System.Text.Json;

namespace Mapvolt.Host.Tests;

/// <summary>What a status says in the cases that a running server does not reach.</summary>
[Trait("Package", "Admin")]
public sealed class AdminStatusUnitTests
{
    [Fact]
    public void A_revision_without_sources_and_layers_has_no_tables()
    {
        using var json = JsonDocument.Parse(
            """{"state":"ready","revision":7,"stored":null,"content_of":null,"keys":null,"sources":[],"layers":[]}"""
        );

        Assert.Equal(
            "Revision 7 is active.\nServer: ready\n\nLayers: 0\n",
            AdminText.Status(json.RootElement, new ProgramName())
        );
    }

    /// <summary>An answer of a false server: the padding of a table must not fill the memory of the client.</summary>
    [Fact]
    public void One_long_name_does_not_widen_every_row()
    {
        var names = Enumerable.Range(0, 2000).Select(n => $"n{n}").Prepend(new string('a', 100_000)).ToList();
        var answer = JsonSerializer.Serialize(
            new
            {
                state = "ready",
                revision = 7,
                stored = (string?)null,
                content_of = (long?)null,
                keys = (string?)null,
                sources = names.Select(name => new
                {
                    name,
                    state = "answers",
                    since = (string?)null,
                }),
                layers = names.Select(name => new
                {
                    name,
                    open = "no",
                    reason = (string?)null,
                }),
            }
        );
        using var json = JsonDocument.Parse(answer);

        var text = AdminText.Status(json.RootElement, new ProgramName());

        Assert.InRange(text.Length, 200_000, 999_999);
        Assert.Contains($"\n  n0{new string(' ', 58)}  answers\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_silent_source_is_silent_from_its_doubt_until_it_answers()
    {
        var state = new ServerState();
        Assert.Equal((SourceState.Answers, null), state.SourceNow("city"));

        var before = DateTimeOffset.UtcNow;
        state.SourceSilent("city");
        var after = DateTimeOffset.UtcNow;
        Assert.Equal((SourceState.InDoubt, null), state.SourceNow("city"));

        Assert.True(state.BeginQuestion("city"));
        state.SourceFailed("city");
        Assert.True(state.Refuse("city"));
        var (now, since) = state.SourceNow("city");
        Assert.Equal(SourceState.Silent, now);
        Assert.InRange(since!.Value, before, after);

        state.SourceWorked("city");
        state.SourceAnswered("city");
        Assert.Equal((SourceState.Answers, null), state.SourceNow("city"));
    }

    /// <summary>An error with an SQLSTATE is an answer, an error without one is none. Only a success ends either.</summary>
    [Fact]
    public void A_database_that_sends_errors_is_told_apart_from_a_silent_one()
    {
        var state = new ServerState();
        state.SourceFailed("city");
        state.SourceAnswered("city");
        var (now, first) = state.SourceNow("city");
        Assert.Equal(SourceState.Failing, now);
        state.SourceFailed("city");
        state.SourceAnswered("city");
        Assert.Equal((SourceState.Failing, first), state.SourceNow("city"));

        state.SourceFailed("city");
        state.SourceSilent("city");
        Assert.Equal(SourceState.Silent, state.SourceNow("city").State);
        Assert.Equal(["city"], state.DownSources);

        // It answers the question with an error again: the errors count from here, not from before the silence.
        var back = DateTimeOffset.UtcNow;
        state.SourceAnswered("city");
        var (again, since) = state.SourceNow("city");
        Assert.Equal(SourceState.Failing, again);
        Assert.InRange(since!.Value, back, DateTimeOffset.UtcNow);

        state.SourceWorked("city");
        Assert.Equal((SourceState.Answers, null), state.SourceNow("city"));
        Assert.Empty(state.DownSources);
    }

    /// <summary>The database answered until the silence began, so the time of an earlier error is not it.</summary>
    [Fact]
    public void A_source_that_goes_silent_after_errors_is_silent_from_then_on()
    {
        var state = new ServerState();
        state.SourceFailed("city");
        state.SourceAnswered("city");
        var error = state.SourceNow("city").Since!.Value;
        SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > error);

        var before = DateTimeOffset.UtcNow;
        state.SourceSilent("city"); // a read that only ran out of time
        var after = DateTimeOffset.UtcNow;
        var (now, since) = state.SourceNow("city");
        Assert.Equal(SourceState.Silent, now);
        Assert.InRange(since!.Value, before, after);

        Assert.True(state.BeginQuestion("city"));
        state.SourceFailed("city");
        Assert.True(state.Refuse("city"));
        Assert.Equal((SourceState.Silent, since), state.SourceNow("city"));
    }
}
