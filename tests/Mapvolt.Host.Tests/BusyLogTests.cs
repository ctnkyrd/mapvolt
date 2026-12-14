using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

public sealed class BusyLogTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task One_line_a_minute_and_only_if_a_map_was_refused()
    {
        var clock = new Clock();
        var reports = new Queue<string?>([null, "3 maps refused as busy: slot wait 3.", null]);
        var asked = new SemaphoreSlim(0);
        var logger = new Lines();
        using var log = new BusyLog(
            () =>
            {
                asked.Release();
                return reports.Dequeue();
            },
            logger,
            clock
        );
        await log.StartAsync(Ct);

        Assert.Equal(TimeSpan.FromMinutes(1), await clock.Period.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(0, asked.CurrentCount); // nothing before the first minute is over
        while (reports.Count > 1) // the last one is taken by the stop
        {
            clock.Tick!();
            Assert.True(await asked.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        }
        await log.StopAsync(Ct);

        Assert.Equal(["Warning 3 maps refused as busy: slot wait 3."], logger.Written);
    }

    [Theory]
    [InlineData("2 maps refused as busy: slot wait 2.", 1)]
    [InlineData(null, 0)]
    public async Task A_normal_stop_writes_the_minute_that_is_not_over(string? report, int lines)
    {
        var clock = new Clock();
        var logger = new Lines();
        using var log = new BusyLog(() => report, logger, clock);
        await log.StartAsync(Ct);
        await clock.Period.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Empty(logger.Written);

        await log.StopAsync(Ct);

        Assert.Equal(lines, logger.Written.Count);
    }

    /// <summary>A minute passes when the test says so.</summary>
    private sealed class Clock : TimeProvider
    {
        public TaskCompletionSource<TimeSpan> Period { get; } = new();
        public Action? Tick { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Tick = () => callback(state);
            Period.SetResult(period);
            return new Timer();
        }

        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() { }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class Lines : ILogger<BusyLog>
    {
        public List<string> Written { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Written.Add($"{logLevel} {formatter(state, exception)}");
    }
}
