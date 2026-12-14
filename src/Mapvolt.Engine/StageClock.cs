using System.Collections.Immutable;
using System.Diagnostics;

namespace Mapvolt.Engine;

internal enum Stage
{
    Plan,
    Fetch,
    Decode,
    Project,
    Sort,
    Draw,
    Encode,
}

/// <summary>
/// Time per stage. <c>fetch</c> is the time spent waiting for the source; it overlaps with the stages that run in a
/// slot, so the sum can be larger than the time of the request. Waiting for a slot is in no stage.
/// </summary>
internal sealed class StageClock(TimeSpan deadline)
{
    private static readonly ImmutableArray<string> _names =
    [
        "plan",
        "fetch",
        "decode",
        "project",
        "sort",
        "draw",
        "encode",
    ];

    private readonly long[] _ticks = new long[_names.Length];
    private readonly long _start = Stopwatch.GetTimestamp();

    /// <summary>The time until the deadline of the map.</summary>
    public TimeSpan Left => deadline - Stopwatch.GetElapsedTime(_start);

    public Running Measure(Stage stage) => new(this, stage, Stopwatch.GetTimestamp());

    public ImmutableArray<(string Stage, double Milliseconds)> Result() =>
        [.. _names.Select((name, i) => (name, Interlocked.Read(ref _ticks[i]) * 1000.0 / Stopwatch.Frequency))];

    public readonly struct Running(StageClock clock, Stage stage, long since) : IDisposable
    {
        public void Dispose() => Interlocked.Add(ref clock._ticks[(int)stage], Stopwatch.GetTimestamp() - since);
    }
}
