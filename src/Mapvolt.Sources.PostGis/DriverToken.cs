namespace Mapvolt.Sources.PostGis;

/// <summary>
/// The token that the driver gets for the work of one request. Npgsql reacts to a cancelled token on the thread that
/// cancels it: it opens a second connection, sends the cancel request and waits for the server. A server that went
/// silent never answers, so the wait lasts as long as the timeout of the connection, and every other callback of the
/// request token, among them the wait of the caller, stands behind it. This token is cancelled on a thread of its own.
/// </summary>
internal sealed class DriverToken : IDisposable
{
    /// <summary>A healthy server stops a cancelled call within milliseconds. A silent one never does.</summary>
    private static readonly TimeSpan _grace = TimeSpan.FromMilliseconds(250);

    private readonly CancellationTokenSource _source = new();
    private readonly CancellationTokenRegistration _registration;

    public DriverToken(CancellationToken request) =>
        _registration = request.UnsafeRegister(
            static source =>
                Task.Factory.StartNew(
                    static s => ((CancellationTokenSource)s!).Cancel(),
                    source,
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning, // it may wait for the network, and a pool thread must not
                    TaskScheduler.Default
                ),
            _source
        );

    public CancellationToken Token => _source.Token;

    /// <summary>
    /// Waits for a call that uses the token. Once <paramref name="request"/> ends, the call has a moment to stop.
    /// False: it has not, and it runs on. Whoever holds something that the call uses keeps it until the call ends.
    /// An error of the call is thrown here.
    /// </summary>
    public static async ValueTask<bool> FinishedAsync(Task call, CancellationToken request)
    {
        if (!call.IsCompleted)
        {
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = request.UnsafeRegister(
                static e => ((TaskCompletionSource)e!).TrySetResult(),
                ended
            );
            if (
                await Task.WhenAny(call, ended.Task).ConfigureAwait(false) != call
                && await Task.WhenAny(call, Task.Delay(_grace)).ConfigureAwait(false) != call
            )
            {
                return false;
            }
        }

        await call.ConfigureAwait(false);
        return true;
    }

    /// <summary>Disposes the token when the call that uses it ends, and observes how it ended.</summary>
    public void DisposeAfter(Task call) =>
        call.ContinueWith(
            static (finished, token) =>
            {
                _ = finished.Exception;
                ((DriverToken)token!).Dispose();
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

    /// <summary>
    /// Ends the registration only. The source is not disposed: <c>Cancel</c> may still run on its thread, and
    /// disposing a source is not safe against that. It has no timer and no wait handle, so the collector takes it.
    /// </summary>
    public void Dispose() => _registration.Dispose();
}
