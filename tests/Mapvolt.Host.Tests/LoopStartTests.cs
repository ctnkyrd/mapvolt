using Mapvolt.Core;
using static Mapvolt.Host.Tests.LoopRig;

namespace Mapvolt.Host.Tests;

/// <summary>The first round of the loop: a source that is down does not stop the start, a table that does not fit does.</summary>
public sealed class LoopStartTests
{
    [Theory]
    [InlineData(ErrorKind.SourceUnavailable)]
    [InlineData(ErrorKind.Busy)]
    public async Task With_one_source_down_the_server_is_ready_and_draws_the_layers_of_the_other(ErrorKind kind)
    {
        var rig = new LoopRig(l => l.Source == "city" ? Fails(kind) : Fits(l));
        await rig.StartAsync();
        await rig.RestAsync();

        Assert.Equal((true, "degraded", 2), (rig.State.IsReady, rig.State.Status, rig.State.UnavailableLayers));
        Assert.Equal(["parks"], rig.Drawn);
        Assert.Equal(["lakes", "roads"], rig.Off);
        Assert.Equal((false, 0, ""), (rig.Stopped, rig.Outcome.ExitCode, rig.Errors.ToString()));
        Assert.Equal(2, rig.Lines.Length);
        Assert.Matches(" warn .* sources.city: 2 layers are unavailable", rig.Lines[0]);
        const string Loaded = "Configuration loaded: 3 layers, 2 of them unavailable, revision 1. The server is ready.";
        Assert.EndsWith(Loaded, rig.Lines[1], StringComparison.Ordinal);
    }

    /// <summary>The operator can correct the document now, so this does not wait for the source that is down.</summary>
    [Fact]
    public async Task Tables_that_do_not_fit_end_the_process_also_if_another_source_is_down()
    {
        var rig = new LoopRig(l =>
            l.Source == "land" ? Fails(ErrorKind.SourceUnavailable, "The land is away.")
            : l.Name == "lakes" ? MissesColumn(l)
            : Dropped(l)
        );
        await rig.StartAsync();
        await UntilAsync(() => rig.Stopped, "the process ends");
        await rig.StopWithinASecondAsync();

        Assert.Equal((1, null, "starting"), (rig.Outcome.ExitCode, rig.State.Current, rig.State.Status));
        var column = Document.Split('\n')[5].IndexOf("cls", StringComparison.Ordinal) + 1;
        var lines = rig.Errors.ToString().TrimEnd().Split('\n');
        Assert.Equal(2, lines.Length); // all misfits, and not the source that is down
        Assert.Matches($@"^m\.yaml:6:{column}: .*layer lakes \(table t\.lakes\) has no column", lines[0]);
        Assert.Matches(@"^m\.yaml:8:3: .*Table t\.roads does not exist\.", lines[1]);
        Assert.Contains(rig.Lines, l => l.Contains(" warn ") && l.Contains("The land is away."));
    }

    /// <summary>A closed stream, or a full disk behind it. The process must end, and somebody must read the reason.</summary>
    [Fact]
    public async Task Tables_that_do_not_fit_end_the_process_also_if_the_error_stream_cannot_be_written()
    {
        var rig = new LoopRig(MissesColumn, errors: new ClosedWriter());
        await rig.StartAsync();
        await UntilAsync(() => rig.Stopped, "the process ends");
        await rig.StopWithinASecondAsync();

        Assert.Equal(1, rig.Outcome.ExitCode);
        Assert.Equal(3, rig.Lines.Count(l => l.Contains(" warn ") && l.Contains("has no column")));
    }

    private sealed class ClosedWriter : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException("Bad file descriptor");
    }

    [Fact]
    public async Task A_source_that_never_answers_holds_the_start_for_30_s_and_is_asked_again_5_s_later()
    {
        var rig = new LoopRig(l => l.Source == "city" ? Hangs(l) : Fits(l));
        await rig.StartAsync();
        await UntilAsync(() => rig.Asked == 3, "all layers are asked");
        rig.Clock.Advance(TimeSpan.FromSeconds(29));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(rig.State.IsReady);
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await rig.RestAsync();
        Assert.Equal(("degraded", 2), (rig.State.Status, rig.State.UnavailableLayers));
        Assert.Equal(["parks"], rig.Drawn);

        rig.Answer = Silent;
        await rig.PassAsync(5);
        Assert.Equal(35, rig.AskedAt("lakes").Union(rig.AskedAt("roads")).Max()); // from the end of the round
        Assert.Equal([0], rig.AskedAt("parks"));
    }

    [Fact]
    public async Task An_unexpected_exception_at_the_start_keeps_the_server_not_ready_until_a_round_works()
    {
        var rig = new LoopRig(_ => throw new InvalidOperationException("boom"));
        await rig.StartAsync();
        await rig.RestAsync();
        await rig.PassAsync(5);
        Assert.Equal((false, false, 0), (rig.State.IsReady, rig.Stopped, rig.Outcome.ExitCode));
        Assert.Contains(rig.Lines, l => l.Contains(" error "));

        rig.Answer = Silent;
        await rig.PassAsync(5);
        Assert.Equal("degraded", rig.State.Status); // silence is no exception: the server comes up
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_ends_a_round_within_a_second_also_if_the_source_ignores_it(bool later)
    {
        var rig = new LoopRig(later ? Silent : Hangs);
        await rig.StartAsync();
        if (later)
        {
            await rig.RestAsync();
            rig.Answer = Hangs;
        }
        var before = later ? rig.Asked : 0;
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await UntilAsync(() => rig.Asked > before, "a round runs");

        await rig.StopWithinASecondAsync();
        Assert.Equal((later, 0), (rig.State.IsReady, rig.Outcome.ExitCode));
    }
}
