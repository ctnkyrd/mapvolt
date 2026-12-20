using Mapvolt.Core;
using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.LoopRig;
using static Mapvolt.Host.Tests.SilentRig;

namespace Mapvolt.Host.Tests;

/// <summary>
/// Stale errors that meet a round of the loop: one that comes while the round runs, after the round has taken the
/// names; one for a layer that the same round switches off; and stale errors of many layers at once. The first round
/// ends at 0 s on the clock, and the clock moves only when the test moves it.
/// </summary>
public sealed class StaleLayerRoundTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static MapvoltException Stale(string layer) =>
        new(
            ErrorKind.SourceUnavailable,
            $"Source city, layer {layer}: the table has changed since the configuration was loaded. "
                + "Ask the operator to check it."
        )
        {
            StaleLayer = layer,
        };

    private static string InspectedAgain(string layer) =>
        $"Layer {layer} no longer fits what was known of its table. It is inspected again.";

    private static double[] Rechecks(SilentRig rig, string layer) =>
        [.. rig.Inspections.Where(i => i.Layer == layer && !i.IsQuestion && i.At > 0).Select(i => i.At)];

    private static string[] Said(SilentRig rig) =>
        [
            .. rig
                .Log.Lines.Where(l => l.Text.StartsWith("Layer ", StringComparison.Ordinal))
                .Select(l => $"{l.Level}: {l.Text}"),
        ];

    /// <summary>
    /// A stale error of roads at 0 s brings the round at 5 s. While that round inspects roads, lakes turns stale. The
    /// round has taken its names already, so lakes waits for the next round, one pace later, at 10 s. The wake must not
    /// be lost: when nothing else is due, the loop would otherwise sleep until the next doubt.
    /// </summary>
    [Fact]
    public async Task A_stale_error_during_a_round_is_inspected_in_the_next_round()
    {
        await using var rig = await StartAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Inspect = async (l, _) =>
        {
            if (l.Name == "roads")
            {
                await gate.Task;
            }
            return await Fits(l);
        };
        rig.Read = (_, _) => Throws(Stale("roads"));
        await rig.MapAsync("roads");
        await rig.RestAsync();
        await rig.StepAsync(4);
        rig.Clock.Advance(Second);
        await UntilAsync(() => Rechecks(rig, "roads").Length > 0, "the check of roads at 5 s");

        rig.Read = (_, _) => Throws(Stale("lakes"));
        await rig.MapAsync("lakes");
        gate.SetResult();
        await rig.RestAsync(); // the round at 5 s is over, before the clock moves again
        await rig.PassUntilAsync(() => Rechecks(rig, "lakes").Length > 0, 10, "the check of lakes after the round");
        await rig.StepAsync(10);

        Assert.Equal([5.0], Rechecks(rig, "roads"));
        Assert.Equal([10.0], Rechecks(rig, "lakes"));
        Assert.Equal(
            [
                $"{LogLevel.Information}: {InspectedAgain("roads")}",
                $"{LogLevel.Information}: {InspectedAgain("lakes")}",
            ],
            Said(rig)
        );
    }

    /// <summary>
    /// Lakes turns stale while the round inspects it, and that inspection switches it off. The next round finds the
    /// name of a layer that is off: no line about it, and nothing breaks.
    /// </summary>
    [Fact]
    public async Task A_layer_switched_off_after_its_stale_error_brings_no_line()
    {
        await using var rig = await StartAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Inspect = async (l, _) =>
        {
            if (l.Name == "lakes")
            {
                await gate.Task;
                return await MissesColumn(l);
            }
            return await Fits(l);
        };
        rig.Read = (_, _) => Throws(Stale("lakes"));
        await rig.MapAsync("lakes");
        await rig.RestAsync();
        await rig.StepAsync(4);
        rig.Clock.Advance(Second);
        await UntilAsync(() => Rechecks(rig, "lakes").Length > 0, "the check of lakes at 5 s");

        await rig.MapAsync("lakes");
        gate.SetResult();
        await UntilAsync(() => rig.State.Current!.Unavailable.Length > 0, "lakes switched off");
        await rig.RestAsync();
        await rig.StepAsync(15);

        Assert.Equal(["lakes"], rig.State.Current!.Unavailable.Select(u => u.Definition.Name));
        Assert.Equal([$"{LogLevel.Information}: {InspectedAgain("lakes")}"], Said(rig));
        Assert.DoesNotContain(rig.Log.Lines, l => l.Level >= LogLevel.Error);
    }

    /// <summary>Stale errors of fifty layers within one pace: one round inspects each of them once, and only them.</summary>
    [Fact]
    public async Task Stale_errors_of_many_layers_bring_one_round_that_inspects_each_once()
    {
        await using var rig = await StartAsync(Many(60));
        string[] stale = [.. Enumerable.Range(1, 50).Select(i => $"l{i}")];
        foreach (var name in stale)
        {
            rig.Read = (_, _) => Throws(Stale(name));
            await Task.WhenAll(rig.MapAsync(name), rig.MapAsync(name));
        }

        await rig.RestAsync();
        await rig.StepAsync(4);
        Assert.DoesNotContain(rig.Inspections, i => i.At > 0);
        rig.Clock.Advance(Second);
        await UntilAsync(() => rig.Inspections.Count(i => i.At > 0) >= stale.Length, "the round at 5 s");
        await rig.StepAsync(15);

        string[] inspected = [.. rig.Inspections.Where(i => i.At > 0).Select(i => $"{i.Layer} at {i.At} s")];
        Assert.Equal(stale.Select(n => $"{n} at 5 s").Order(), inspected.Order());
        Assert.Empty(rig.Questions());
        Assert.Equal(stale.Length, Said(rig).Length);
        Assert.Equal("ready", rig.State.Status);
    }
}
