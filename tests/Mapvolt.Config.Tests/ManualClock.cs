namespace Mapvolt.Config.Tests;

/// <summary>
/// A clock that stands still until a test moves it. Its timers fire once, inside <see cref="Advance"/>. The tests of
/// <c>Host</c> use this file too.
/// </summary>
internal sealed class ManualClock : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Timer, long> _due = [];
    private long _now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>For each timer that waits: the time it was set to, not what is left of it.</summary>
    public TimeSpan[] Waits
    {
        get
        {
            lock (_lock)
            {
                return [.. _due.Keys.Select(t => t.Length)];
            }
        }
    }

    public override long GetTimestamp() => Interlocked.Read(ref _now);

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, () => callback(state));
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        Timer[] due;
        lock (_lock)
        {
            var now = Interlocked.Add(ref _now, by.Ticks);
            due = [.. _due.Where(t => t.Value <= now).Select(t => t.Key)];
            Array.ForEach(due, t => _due.Remove(t));
        }

        Array.ForEach(due, t => t.Fire()); // outside the lock: it may come back to this clock
    }

    private sealed class Timer(ManualClock clock, Action fire) : ITimer
    {
        public TimeSpan Length { get; private set; }

        public void Fire() => fire();

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._lock)
            {
                clock._due.Remove(this);
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    Length = dueTime;
                    clock._due[this] = clock._now + dueTime.Ticks;
                }
            }

            return true;
        }

        public void Dispose() => Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
