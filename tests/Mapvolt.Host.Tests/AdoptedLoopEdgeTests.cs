using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

/// <summary>The lines of a load by a loop that is stopped before its first word, and faults that come back later.</summary>
public sealed class AdoptedLoopEdgeTests
{
    private const string Dropped = "Table t.lakes does not exist.";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The switch starts the loop on another thread. A stop or the next switch can be faster than that.</summary>
    [Fact]
    public async Task A_loop_that_is_stopped_before_its_first_line_says_nothing()
    {
        var log = new CapturedLog();
        var next = await FakeConfiguration.CreateAsync(2, log: new LoggerFactory([log]), ask: ["lakes"]);

        await next.Live.Loop!.StopAsync(Ct);
        await next.Live.Loop.StartAsync(Ct);
        await SilentRig.SettleAsync();

        Assert.Empty(log.Lines);
        Assert.Empty(next.Asked);
    }

    /// <summary>The load told that the table is missing. It returns, and is dropped once more: that is news.</summary>
    [Fact]
    public async Task A_fault_of_the_load_that_was_repaired_and_comes_back_is_told_again()
    {
        var (clock, log) = (new ManualClock(), new CapturedLog());
        var next = await FakeConfiguration.CreateAsync(
            2,
            clock,
            new LoggerFactory([log]),
            answer: layer => layer.Name == "lakes" ? LoopRig.Dropped(layer) : LoopRig.Fits(layer),
            ask: ["lakes"]
        );
        await next.Live.Loop!.StartAsync(Ct);
        await RestsAsync(1);
        Assert.Equal(1, Told());

        next.Inspect = (layer, _) => LoopRig.Fits(layer);
        clock.Advance(TimeSpan.FromMinutes(1));
        await LoopRig.UntilAsync(() => next.Live.State.Current!.Layers.ContainsKey("lakes"), "lakes is drawn");
        next.Inspect = (layer, _) => LoopRig.Dropped(layer);
        next.Live.State.LayerStale("lakes");
        await LoopRig.UntilAsync(
            () =>
            {
                clock.Advance(TimeSpan.FromSeconds(1)); // the pace of the loop
                return next.Live.State.Current!.Unavailable.Length == 1;
            },
            "lakes is off again"
        );
        await LoopRig.UntilAsync(() => Told() == 2, "the fault is told again");
        await next.Live.Loop.StopAsync(Ct);

        int Told() => log.Lines.Count(l => l.Text.EndsWith(Dropped, StringComparison.Ordinal));

        // A table that does not fit is asked again after a minute. No limit inside a round is that long.
        Task RestsAsync(int asked) =>
            LoopRig.UntilAsync(
                () => next.Asked.Length == asked && clock.Waits is [var wait] && wait == TimeSpan.FromMinutes(1),
                "the loop rests"
            );
    }

    /// <summary>A log that fails once must not end the loop: nobody would ask the silent sources any more.</summary>
    [Fact]
    public async Task A_log_that_fails_at_the_load_does_not_end_the_loop()
    {
        var clock = new ManualClock();
        var next = await FakeConfiguration.CreateAsync(2, clock, new FailingOnce(), off: ["parks"]);
        next.Inspect = (layer, _) => LoopRig.Fits(layer);

        await next.Live.Loop!.StartAsync(Ct);
        await LoopRig.UntilAsync(
            () =>
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                return next.Live.State.Current!.Layers.Count == 3;
            },
            "parks can be drawn"
        );
        await next.Live.Loop.StopAsync(Ct);
    }

    private sealed class FailingOnce : ILoggerFactory, ILogger
    {
        private int _lines;

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider) { }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (Interlocked.Increment(ref _lines) == 1)
            {
                throw new IOException("the disk is full");
            }
        }

        public void Dispose() { }
    }
}
