using System.Diagnostics;
using System.Net;
using Mapvolt.Host;
using Microsoft.AspNetCore.Builder;

namespace Mapvolt.Acceptance.Tests.Support;

/// <summary>The real server in this process, on a free port, with one document.</summary>
public sealed class TestServer : IAsyncDisposable
{
    private static readonly TimeSpan ReadyLimit = TimeSpan.FromSeconds(30);

    private readonly WebApplication _app;
    private readonly string _folder;

    private TestServer(WebApplication app, string folder)
    {
        _app = app;
        _folder = folder;
        Client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(60) };
    }

    public HttpClient Client { get; }

    /// <summary>For the one thing that HTTP does not show: the memory accounted for.</summary>
    public IServiceProvider Services => _app.Services;

    public int Port => Client.BaseAddress!.Port;

    /// <summary>Starts the server and waits until it is ready. Without a document it starts with no layers.</summary>
    public static async Task<TestServer> StartAsync(string? document, bool waitUntilReady = true)
    {
        var folder = Directory.CreateTempSubdirectory("mapvolt-acceptance-").FullName;
        List<string> args = ["serve", "--listen", "127.0.0.1:0", "--data-dir", Path.Combine(folder, "data")];
        if (document is not null)
        {
            var file = Path.Combine(folder, "mapvolt.yaml");
            await File.WriteAllTextAsync(file, document);
            args.InsertRange(1, ["--config", file]);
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
        var server = new TestServer(app, folder);
        try
        {
            if (waitUntilReady)
            {
                await server.UntilReadyAsync();
            }
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    /// <summary>503 means "not yet". Any other answer than 200 is an error and ends the wait at once.</summary>
    public async Task UntilReadyAsync()
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            using var answer = await Client.GetAsync("/health/ready");
            if (answer.StatusCode == HttpStatusCode.OK)
            {
                return;
            }
            Assert.True(
                answer.StatusCode == HttpStatusCode.ServiceUnavailable,
                $"GET /health/ready answered {(int)answer.StatusCode}, expected 200 or 503."
            );
            Assert.True(watch.Elapsed < ReadyLimit, $"The server was not ready after {ReadyLimit}.");
            await Task.Delay(50);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            await _app.StopAsync(limit.Token);
        }
        await _app.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }
}

/// <summary>One server for all tests of a class, started by the first test that needs it.</summary>
public abstract class SharedServer(string document) : IAsyncDisposable
{
    private Task<TestServer>? _server;

    public Task<TestServer> GetAsync(TestDatabase database)
    {
        _ = database.ConnectionString; // skips or fails before a server is started
        return _server ??= TestServer.StartAsync(document);
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        if (_server is { IsCompletedSuccessfully: true })
        {
            await (await _server).DisposeAsync();
        }
    }
}
