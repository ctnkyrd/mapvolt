using Microsoft.AspNetCore.Builder;

namespace Mapvolt.Host.Tests;

/// <summary>The host in this process on a free port, with an optional document.</summary>
internal sealed class RunningHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _folder;

    private RunningHost(WebApplication app, string folder)
    {
        _app = app;
        _folder = folder;
        Client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(30) };
    }

    public HttpClient Client { get; }

    public IServiceProvider Services => _app.Services;

    /// <param name="document">Null: the server starts without <c>--config</c>.</param>
    /// <param name="data">The directory of revisions; null: one of its own that does not exist yet.</param>
    public static async Task<RunningHost> StartAsync(string? document = null, string? data = null)
    {
        var folder = Directory.CreateTempSubdirectory("mapvolt-host-tests-").FullName;
        List<string> args = ["serve", "--listen", "127.0.0.1:0", "--data-dir", data ?? Path.Combine(folder, "data")];
        if (document is not null)
        {
            var file = Path.Combine(folder, "mapvolt.yaml");
            await File.WriteAllTextAsync(file, document);
            args.AddRange(["--config", file]);
        }
        WebApplication app;
        try
        {
            app = MapvoltHost.Build([.. args]);
        }
        catch
        {
            Directory.Delete(folder, recursive: true);
            throw;
        }
        await app.StartAsync();
        var host = new RunningHost(app, folder);
        if (document is not null || data is not null)
        {
            try
            {
                await host.UntilReadyAsync();
            }
            catch
            {
                await host.DisposeAsync(); // it holds the lock of its directory
                throw;
            }
        }
        return host;
    }

    public async Task UntilReadyAsync()
    {
        var limit = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < limit)
        {
            using var answer = await Client.GetAsync("/health/ready");
            if (answer.IsSuccessStatusCode)
            {
                return;
            }
            await Task.Delay(20);
        }
        throw new TimeoutException("The host was not ready after 20 seconds.");
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await _app.StopAsync(limit.Token);
        await _app.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }
}
