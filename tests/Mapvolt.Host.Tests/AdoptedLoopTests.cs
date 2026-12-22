using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mapvolt.Host.Tests;

/// <summary>
/// What the loop of a second configuration says. The snapshot was compiled before the loop began, so the loop writes the
/// lines of that load when it starts, and knows from then on what has been said.
/// </summary>
public sealed class AdoptedLoopTests
{
    private const string NoIndex = "No spatial index on t.parks.";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<LayerFacts> Warns(LayerDefinition layer) =>
        (await LoopRig.Fits(layer)) with
        {
            Warnings = [NoIndex],
        };

    private static int Loads(CapturedLog log) =>
        log.Lines.Count(l => l.Text.StartsWith("Configuration loaded: ", StringComparison.Ordinal));

    [Fact]
    public async Task A_switch_that_is_refused_says_nothing_and_the_one_that_works_says_the_load_once()
    {
        var clock = new ManualClock();
        var first = await FakeConfiguration.CreateAsync(1, clock);
        var all = new LiveConfigurations(first.Live, new HostOptions(), NullLogger<LiveConfigurations>.Instance, clock);
        var log = new CapturedLog();
        var third = await FakeConfiguration.CreateAsync(3, clock, new LoggerFactory([log]));
        var end = new TaskCompletionSource();
        var request = all.Wrap(_ => end.Task)(new DefaultHttpContext());
        all.Switch((await FakeConfiguration.CreateAsync(2, clock)).Live);

        Assert.Throws<InvalidOperationException>(() => all.Switch(third.Live)); // the first one is still open
        await SilentRig.SettleAsync();
        Assert.Empty(log.Lines);

        end.SetResult();
        await request;
        await all.UntilSettledAsync(Ct);
        all.Switch(third.Live);
        await LoopRig.UntilAsync(() => Loads(log) == 1, "the lines of the load");
        clock.Advance(TimeSpan.FromMinutes(5));
        await SilentRig.SettleAsync();
        Assert.Equal(1, Loads(log));
        Assert.Empty(FakeConfiguration.AfterLoad(log));
        await all.StopAsync(Ct);
    }

    /// <summary>
    /// lakes was off before the change and still does not fit. parks is drawn, but its source did not answer the compile. The
    /// loop asks both and gets what the load has said already.
    /// </summary>
    [Fact]
    public async Task The_loop_repeats_no_warning_of_the_load_and_still_says_a_new_one()
    {
        var (clock, log) = (new ManualClock(), new CapturedLog());
        Func<LayerDefinition, Task<LayerFacts>> answer = layer =>
            layer.Name switch
            {
                "lakes" => LoopRig.Dropped(layer),
                "parks" => Warns(layer),
                _ => LoopRig.Fits(layer),
            };
        var logs = new LoggerFactory([log]);
        var next = await FakeConfiguration.CreateAsync(2, clock, logs, answer: answer, ask: ["lakes", "parks"]);
        Assert.Empty(log.Lines);

        await next.Live.Loop!.StartAsync(Ct);
        await AskedAsync(2);
        clock.Advance(TimeSpan.FromMinutes(1));
        await AskedAsync(3);

        Assert.Equal(1, Loads(log));
        Assert.Empty(FakeConfiguration.AfterLoad(log));
        foreach (var text in new[] { "Table t.lakes does not exist.", NoIndex })
        {
            Assert.Single(log.Lines, l => l.Text.EndsWith(text, StringComparison.Ordinal));
        }
        next.Inspect = (layer, _) => LoopRig.MissesColumn(layer);
        clock.Advance(TimeSpan.FromMinutes(1));
        await AskedAsync(4);
        Assert.Contains("cls", Assert.Single(FakeConfiguration.AfterLoad(log)), StringComparison.Ordinal);
        await next.Live.Loop.StopAsync(Ct);

        // Until the loop has asked this often and sleeps for a minute, as it does for a table that does not fit.
        Task AskedAsync(int times) =>
            LoopRig.UntilAsync(
                () => next.Asked.Length == times && clock.Waits is [var wait] && wait == TimeSpan.FromMinutes(1),
                $"{times} questions and a rest"
            );
    }
}
