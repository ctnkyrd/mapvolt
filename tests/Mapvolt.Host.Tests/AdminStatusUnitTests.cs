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

    [Fact]
    public void A_source_does_not_answer_since_its_first_failure_until_it_answers()
    {
        var state = new ServerState();
        Assert.Equal((null, false), state.SourceNow("city"));

        state.SourceSilent("city");
        Assert.Equal((null, true), state.SourceNow("city"));

        state.SourceFailed("city");
        var first = state.SourceNow("city").Since;
        state.SourceFailed("city");
        Assert.NotNull(first);
        Assert.Equal((first, false), state.SourceNow("city"));

        state.SourceWorked("city");
        state.SourceAnswered("city");
        Assert.Equal((null, false), state.SourceNow("city"));
    }

    /// <summary>A read that only ran out of time counts from the doubt, not from the failed question after it.</summary>
    [Fact]
    public void A_refused_source_counts_from_the_doubt()
    {
        var state = new ServerState();
        var before = DateTimeOffset.UtcNow;
        state.SourceSilent("city");
        var after = DateTimeOffset.UtcNow;
        Assert.True(state.BeginQuestion("city"));
        state.SourceFailed("city");
        Assert.True(state.Refuse("city"));

        var (since, doubt) = state.SourceNow("city");

        Assert.False(doubt);
        Assert.InRange(since!.Value, before, after);
    }
}
