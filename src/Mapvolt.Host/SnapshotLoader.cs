using Mapvolt.Config;
using Mapvolt.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>
/// Compiles the document against the databases, after the port is open. A database that does not answer is asked
/// again every 5 seconds, and the server is not ready until it has answered. Errors that the database shows in the
/// document end the process with exit code 1.
/// </summary>
internal sealed partial class SnapshotLoader(
    ConfigurationDocument document,
    string file,
    IVectorSources sources,
    IProjection projection,
    ServerState state,
    Outcome outcome,
    Secrets secrets,
    IHostApplicationLifetime lifetime,
    ILogger<SnapshotLoader> logger,
    TextWriter errorStream,
    TimeSpan retry
) : IHostedService
{
    /// <summary>Document of the first start. The revision store of package 8 brings the others.</summary>
    public const long FirstRevision = 1;

    /// <summary>How long a source that does not answer is left alone.</summary>
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _stopping = new();
    private Task _running = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // The port is open when this fires, and not before.
        lifetime.ApplicationStarted.Register(() => _running = Task.Run(RunAsync));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        await _running.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunAsync()
    {
        var ct = _stopping.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (await TryLoadAsync(ct))
                {
                    return;
                }
                await Task.Delay(retry, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The server is stopping.
        }
    }

    /// <summary>True when the loading is over: the snapshot is active, or the document was refused.</summary>
    private async Task<bool> TryLoadAsync(CancellationToken ct)
    {
        try
        {
            var result = await SnapshotCompiler.CompileAsync(document, FirstRevision, sources, projection, ct);
            foreach (var warning in result.Warnings)
            {
                Warned(ConfigFile.Line(file, warning));
            }
            if (result.Snapshot is { } snapshot)
            {
                state.Activate(snapshot);
                Loaded(Counted(snapshot.Layers.Count, "layer", "layers"), snapshot.Revision);
                return true;
            }
            Refuse(result.Errors.Select(e => ConfigFile.Line(file, e)));
            return true;
        }
        catch (MapvoltException error) when (error.Kind is ErrorKind.SourceUnavailable or ErrorKind.Busy)
        {
            // Nothing is wrong with the document. The database may start later than we do.
            Waiting(error, (int)retry.TotalSeconds);
            return false;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // A bug of ours, or a state of the database that we did not foresee. The server stays alive and not
            // ready, which everybody sees, instead of leaving in a loop of restarts.
            Failed(error, (int)retry.TotalSeconds);
            return false;
        }
    }

    private void Refuse(IEnumerable<string> lines)
    {
        var all = lines.ToList();
        foreach (var line in all)
        {
            errorStream.WriteLine(secrets.Clean(line));
        }
        Refused(Counted(all.Count, "error", "errors"));
        outcome.Fail();
        lifetime.StopApplication();
    }

    [LoggerMessage(LogLevel.Information, "Configuration loaded: {Layers}, revision {Revision}. The server is ready.")]
    private partial void Loaded(string layers, long revision);

    [LoggerMessage(LogLevel.Warning, "Configuration: {Warning}")]
    private partial void Warned(string warning);

    [LoggerMessage(LogLevel.Warning, "A source does not answer. The server is not ready. Trying again in {Seconds} s.")]
    private partial void Waiting(Exception error, int seconds);

    [LoggerMessage(
        LogLevel.Error,
        "The configuration could not be compiled. The server is not ready. Trying again in {Seconds} s."
    )]
    private partial void Failed(Exception error, int seconds);

    [LoggerMessage(
        LogLevel.Critical,
        "The configuration does not fit the database: {Errors}, listed on the error stream. Stopping."
    )]
    private partial void Refused(string errors);

    private static string Counted(int count, string one, string many) => $"{count:N0} {(count == 1 ? one : many)}";
}
