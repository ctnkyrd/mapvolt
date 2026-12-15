using Microsoft.Extensions.Hosting;

namespace Mapvolt.Host;

/// <summary>Starts the thread of the file of keys with the server, before the port opens.</summary>
internal sealed class KeyFileService(KeyFile keys) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        keys.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
