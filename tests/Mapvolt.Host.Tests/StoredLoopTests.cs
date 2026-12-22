using Mapvolt.Core;
using static Mapvolt.Host.Tests.LoopRig;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The first round of a stored revision. Somebody accepted it before, so a table that changed since then takes its own
/// layers away and never the server.
/// </summary>
[Trait("Package", "Start")]
public sealed class StoredLoopTests
{
    [Fact]
    public async Task A_table_that_does_not_fit_takes_away_its_layer_and_is_told_once()
    {
        var rig = new LoopRig(l => l.Name == "lakes" ? MissesColumn(l) : Fits(l), revision: 2);
        await rig.StartAsync();
        await rig.RestAsync();

        Assert.Equal((false, 0, ""), (rig.Stopped, rig.Outcome.ExitCode, rig.Errors.ToString()));
        Assert.Equal((2L, "degraded", 1), (rig.State.Current!.Revision, rig.State.Status, rig.State.UnavailableLayers));
        Assert.Equal(["parks", "roads"], rig.Drawn);
        Assert.Equal(["lakes"], rig.Off);
        Assert.Equal(
            "It does not fit its table any more; the operator has to check it.",
            rig.State.Current.Unavailable[0].Reason
        );
        Assert.Equal(2, rig.Lines.Length);
        Assert.Matches(@" warn .*: Configuration: revision 2:6:\d+: .*cls", rig.Lines[0]);
        Assert.EndsWith(
            ": Configuration loaded: 3 layers, 1 of them unavailable, revision 2. The server is ready.",
            rig.Lines[1],
            StringComparison.Ordinal
        );

        await rig.PassAsync(180);
        Assert.Equal([0, 60, 120, 180], rig.AskedAt("lakes"));
        Assert.Equal(2, rig.Lines.Length);

        rig.Answer = Fits;
        await rig.PassAsync(59);
        rig.Clock.Advance(TimeSpan.FromSeconds(1)); // the last round: after it nothing is left to ask
        await UntilAsync(() => rig.Lines.Length > 2, "the layer is back");
        Assert.Equal((2L, "ready"), (rig.State.Current.Revision, rig.State.Status));
        Assert.EndsWith(": 1 layer can be drawn now: lakes.", rig.Lines[^1], StringComparison.Ordinal);
        await rig.StopWithinASecondAsync();
    }

    [Fact]
    public async Task Many_layers_that_do_not_fit_are_one_line()
    {
        var rig = new LoopRig(Dropped, Many(11), revision: 2);
        await rig.StartAsync();
        await rig.RestAsync();

        Assert.Equal((false, 11), (rig.Stopped, rig.State.UnavailableLayers));
        Assert.Equal(2, rig.Lines.Length);
        Assert.EndsWith(
            ": Configuration: 11 layers do not fit the database any more: l1, l2, l3, l4, l5, l6, l7, l8, l9, l10 and 1 more.",
            rig.Lines[0],
            StringComparison.Ordinal
        );
        await rig.StopWithinASecondAsync();
    }

    /// <summary>First what the document itself says, then its tables, then who sees it, and at the end that it is ready.</summary>
    [Fact]
    public async Task The_lines_of_a_load_have_an_order()
    {
        var rig = new LoopRig(
            async l =>
                l.Name == "lakes" ? await MissesColumn(l) : (await Fits(l)) with { Warnings = [$"Look at {l.Name}."] },
            "clients: { unused: {} }\n" + Document.Replace("[cls] }", "[cls], access: { public: all } }"),
            revision: 42
        );
        await rig.StartAsync();
        await rig.RestAsync();

        string[] expected =
        [
            ": Configuration: revision 42:1:",
            ": Configuration: revision 42:7:",
            ": Public layers: ",
            ": Configuration: clients are named, but",
            ": Configuration: layers.parks: Look at parks.",
            ": Configuration: layers.roads: Look at roads.",
            ": Configuration loaded: ",
        ];
        Assert.Equal(expected.Length, rig.AllLines.Length);
        Assert.All(expected.Zip(rig.AllLines), pair =>
            Assert.Contains(pair.First, pair.Second, StringComparison.Ordinal)
        );
        await rig.StopWithinASecondAsync();
    }
}
