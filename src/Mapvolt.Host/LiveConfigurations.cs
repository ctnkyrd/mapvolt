using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>The configuration that the server works with. It counts every request at the one that it began with.</summary>
internal sealed class LiveConfigurations : ISnapshotProvider, IHostedService, IAsyncDisposable
{
    // A running map ends at its deadline, and the answer needs a moment to leave.
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(2);

    private readonly HostOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private LiveConfiguration _active;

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
        var active = Active;
        return active.State.Current?.Revision == snapshot.Revision ? active : throw Closed();
    }

    public Task StartAsync(CancellationToken cancellationToken) =>
        Active.Loop?.StartAsync(cancellationToken) ?? Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) =>
        Active.Loop?.StopAsync(cancellationToken) ?? Task.CompletedTask;

    /// <summary>The container calls it more than once: it knows this object as several services.</summary>
    public ValueTask DisposeAsync() => Active.DisposeAsync();

    private static TimeSpan ShutdownTimeOf(LiveConfiguration configuration) =>
        configuration.Document.Server.Limits.Deadline + ShutdownGrace;
}

/// <summary>Draws each map with the renderer of the configuration that its snapshot belongs to.</summary>
internal sealed class ConfigurationRenderer(LiveConfigurations all) : IMapRenderer
{
    public ValueTask<MapResult> RenderAsync(Snapshot snapshot, MapRequest request, CancellationToken ct) =>
        all.Of(snapshot).Renderer.RenderAsync(snapshot, request, ct);
}
