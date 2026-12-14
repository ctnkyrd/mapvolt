using System.Diagnostics;
using System.IO.Pipelines;

namespace Mapvolt.Protocols.Wms;

/// <summary>
/// The body of one answer, under a <see cref="SlowClientRule"/>. Whoever writes flushes piece by piece; a flush that
/// has to wait for the client waits until the rule ends and then cuts the connection. After that it returns as for
/// any client that left.
/// </summary>
/// <remarks>
/// Progress is what the system takes from us, not what the client reads. The two stay close only if the system holds
/// little: the host limits the unsent bytes of a connection (ListenSocket). On Linux a client that reads steadily
/// then lets a flush return after about 100 KB, at most 225 KB in our measurements. Where that limit does not exist,
/// as on Windows, a standstill is seen only as exactly as the send buffer allows.
/// <para>
/// The rate of Kestrel (MinResponseDataRate) cannot do this. With a Content-Length it counts only the bytes given to
/// WriteAsync, not those of GetSpan and Advance, so each flush of a map would get the grace period and no more. At
/// 8 KB a second a step of 100 KB takes longer than that. Bytes that it does count add time to the whole
/// connection, so fast answers would pay for a long standstill in a later one.
/// (TimeoutControl.BytesWrittenToBuffer and Http1OutputProducer.Advance in ASP.NET Core 10.0.)
/// </para>
/// </remarks>
/// <param name="cut">Ends the connection. Never called after the flush that was waiting has returned.</param>
internal sealed class PacedWriter(PipeWriter inner, SlowClientRule rule, Action cut) : PipeWriter
{
    private readonly long _started = Stopwatch.GetTimestamp();
    private long _bytes;

    public override Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);

    public override Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);

    public override void Advance(int bytes)
    {
        inner.Advance(bytes);
        _bytes += bytes;
    }

    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
    {
        var flush = inner.FlushAsync(cancellationToken);
        return flush.IsCompleted ? flush : WaitAsync(flush);
    }

    public override void CancelPendingFlush() => inner.CancelPendingFlush();

    public override void Complete(Exception? exception = null) => inner.Complete(exception);

    private async ValueTask<FlushResult> WaitAsync(ValueTask<FlushResult> flush)
    {
        // Disposing waits for a cut that is running, so it can never hit the next request of the connection.
        await using var timer = new Timer(static cut => ((Action)cut!)(), cut, TimeLeft(), Timeout.InfiniteTimeSpan);
        return await flush.ConfigureAwait(false);
    }

    /// <summary>
    /// The bytes of the waiting flush count as taken: a client at exactly the least rate has then always time left.
    /// </summary>
    private TimeSpan TimeLeft()
    {
        var average =
            rule.Grace
            + TimeSpan.FromSeconds((double)_bytes / rule.BytesPerSecond)
            - Stopwatch.GetElapsedTime(_started);
        var left = average < rule.Standstill ? average : rule.Standstill;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }
}
