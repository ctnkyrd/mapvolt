using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>
/// The configuration that the server works with, and beside it for a short time the one that it replaced. Every request is
/// counted at the one that it began with. The replaced one is closed when all of its requests have ended, or when none of
/// them can still read (<see cref="LiveConfiguration.LongestReads"/>), whichever is first.
/// </summary>
/// <remarks>
/// A request takes no lock. The replaced configuration is written before the active one and forgotten after it is closed,
/// so a request that knows a snapshot finds its configuration in one of the two, or it is closed.
/// </remarks>
internal sealed partial class LiveConfigurations : ISnapshotProvider, IHostedService, IAsyncDisposable
{
    // A running map ends at its deadline, and the answer needs a moment to leave.
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(2);

    private readonly HostOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _disposing = new();

    // Held for a few assignments, never over an await.
    private readonly Lock _gate = new();
    private LiveConfiguration _active;
    private LiveConfiguration? _replaced; // open beside the active one; null: none
    private Task _closing = Task.CompletedTask; // ends after _replaced is null again, and never fails
    private bool _isStopping;

    /// <param name="options">
    /// The very object that the host reads when it stops. Its shutdown time follows the configuration.
    /// </param>
    public LiveConfigurations(
        LiveConfiguration first,
        HostOptions options,
        ILogger<LiveConfigurations> logger,
        TimeProvider? time = null
    )
    {
        (_active, _options, _logger, _time) = (first, options, logger, time ?? TimeProvider.System);
        _options.ShutdownTimeout = ShutdownTimeOf(first);
    }

    public LiveConfiguration Active => Volatile.Read(ref _active);

    public Snapshot? Current => Active.State.Current;

    /// <summary>For a request whose configuration was closed before it could read.</summary>
    public static MapvoltException Closed() =>
        new(ErrorKind.Busy, "The configuration changed while this request was waiting. Send it again.");

    /// <summary>The step around every other step of a request. It allocates nothing if the request ends at once.</summary>
    public RequestDelegate Wrap(RequestDelegate next) =>
        context =>
        {
            var configuration = Active;
            while (!configuration.TryEnter())
            {
                configuration = Active; // replaced since the line before, so another one is active already
            }
            Task work;
            try
            {
                work = next(context);
            }
            catch
            {
                configuration.Leave();
                throw;
            }
            if (!work.IsCompletedSuccessfully)
            {
                return LeaveAfterAsync(work, configuration);
            }
            configuration.Leave();
            return work;
        };

    private static async Task LeaveAfterAsync(Task work, LiveConfiguration configuration)
    {
        try
        {
            await work.ConfigureAwait(false);
        }
        finally
        {
            configuration.Leave();
        }
    }

    /// <summary>
    /// The configuration that made this snapshot, known by its revision: every round of a loop keeps the number.
    /// </summary>
    /// <exception cref="MapvoltException"><c>Busy</c>: the configuration of this snapshot is closed.</exception>
    public LiveConfiguration Of(Snapshot snapshot)
    {
        var active = Active; // before the replaced one, see the remarks
        if (Made(active, snapshot))
        {
            return active;
        }
        return Volatile.Read(ref _replaced) is { } replaced && Made(replaced, snapshot) ? replaced : throw Closed();
    }

    private static bool Made(LiveConfiguration configuration, Snapshot snapshot) =>
        configuration.State.Current?.Revision == snapshot.Revision;

    /// <summary>
    /// Ends when no replaced configuration is open. Call it before the next one is compiled, so that there are never
    /// the connections of three: nothing before the compile opens one.
    /// </summary>
    public Task UntilSettledAsync(CancellationToken ct) => Volatile.Read(ref _closing).WaitAsync(ct);

    /// <summary>
    /// Makes <paramref name="next"/> the active configuration at once and starts its loop. The one before it is closed in
    /// the background. The caller keeps <paramref name="next"/>, and has to dispose it, only if this throws.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="next"/> has no snapshot, was active before, or has the revision of the active one. Or a replaced
    /// configuration is still open, or the server is stopping. Nothing was changed.
    /// </exception>
    public void Switch(LiveConfiguration next)
    {
        lock (_gate)
        {
            var old = _active;
            if (next.State.Current is not { } snapshot)
            {
                throw new InvalidOperationException("The next configuration has no snapshot.");
            }
            // Requests would look for one that lets them in for ever, or read from the connections of the other one.
            if (next.IsRetired || Made(old, snapshot))
            {
                throw new InvalidOperationException(
                    $"The next configuration, revision {snapshot.Revision}, is active or was active before."
                );
            }
            if (_replaced is not null)
            {
                throw new InvalidOperationException("The configuration that was replaced before is still open.");
            }
            if (_isStopping)
            {
                throw new InvalidOperationException("The server is stopping."); // nobody would stop the next loop
            }

            var (before, after) = (ShutdownTimeOf(old), ShutdownTimeOf(next));
            _options.ShutdownTimeout = before > after ? before : after;
            Volatile.Write(ref _replaced, old);
            Volatile.Write(ref _active, next);
            // Not earlier: a request that is not let in goes on to the active one.
            var left = old.Retire();
            _ = next.Loop?.StartAsync(CancellationToken.None); // the server has started, so this only starts a task
            Volatile.Write(ref _closing, Task.Run(() => CloseAsync(old, left)));
        }
    }

    /// <summary>
    /// The end of a replaced configuration. Its loop has no longer than its requests: neither can hold the place for ever,
    /// and an error is told and frees the place all the same.
    /// </summary>
    private async Task CloseAsync(LiveConfiguration old, Task left)
    {
        try
        {
            try
            {
                var stopped = old.Loop?.StopAsync(CancellationToken.None) ?? Task.CompletedTask;
                await Task.WhenAll(stopped, left)
                    .WaitAsync(old.LongestReads, _time, _disposing.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException)
            {
                // Whoever is still inside is not waited for: a client that is slow to take its answer, or the server ends.
            }
            finally
            {
                await old.DisposeAsync().ConfigureAwait(false); // also after an error of the loop
            }
            // A cancelled request has left, but a silent database can hold its read, and the next compile must not start
            // beside it. When the server ends there is none.
            await old.EndedAsync().WaitAsync(_disposing.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposing.IsCancellationRequested)
        {
            // The process ends, and the connections with it.
        }
        catch (Exception error)
        {
            NotClosed(error);
        }
        finally
        {
            lock (_gate)
            {
                _options.ShutdownTimeout = ShutdownTimeOf(_active);
                Volatile.Write(ref _replaced, null);
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) =>
        Active.Loop?.StartAsync(cancellationToken) ?? Task.CompletedTask;

    /// <summary>After it no switch is possible. The loop of a replaced configuration was told to stop at the switch.</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _isStopping = true;
        }
        return Active.Loop?.StopAsync(cancellationToken) ?? Task.CompletedTask;
    }

    /// <summary>
    /// Closes both without waiting for their requests: the host has waited for them already. The container calls it more
    /// than once, because it knows this object as several services.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _isStopping = true;
        }
        await _disposing.CancelAsync().ConfigureAwait(false);
        await _closing.ConfigureAwait(false);
        await Active.DisposeAsync().ConfigureAwait(false);
    }

    private static TimeSpan ShutdownTimeOf(LiveConfiguration configuration) =>
        configuration.Document.Server.Limits.Deadline + ShutdownGrace;

    [LoggerMessage(
        LogLevel.Warning,
        "The configuration that was replaced could not be closed. Its connections may stay open until the server ends."
    )]
    private partial void NotClosed(Exception error);
}

/// <summary>Draws each map with the renderer of the configuration that its snapshot belongs to.</summary>
internal sealed class ConfigurationRenderer(LiveConfigurations all) : IMapRenderer
{
    public ValueTask<MapResult> RenderAsync(Snapshot snapshot, MapRequest request, CancellationToken ct) =>
        all.Of(snapshot).Renderer.RenderAsync(snapshot, request, ct);
}
