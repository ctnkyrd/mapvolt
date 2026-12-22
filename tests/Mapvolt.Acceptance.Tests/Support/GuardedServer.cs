using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Mapvolt.Acceptance.Tests.Support;

/// <summary>
/// The built program as a process of its own, for requests that may take all memory or never end. It is stopped as
/// soon as it holds more memory than allowed, so neither the tests nor the machine go down with it. It also shows
/// the log as an operator sees it.
/// </summary>
public sealed class GuardedServer : IAsyncDisposable
{
    /// <summary>A map of 4096 x 4096 pixels needs about 0.3 GB on top of the runtime.</summary>
    public const long DefaultMemoryLimit = 1_500_000_000;

    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    private readonly Process _process;
    private readonly string _folder;
    private readonly long _memoryLimit;
    private readonly StringBuilder _log = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _watching;
    private string? _stoppedBecause;

    private GuardedServer(ProcessStartInfo start, int port, string folder, long memoryLimit, TimeSpan requestLimit)
    {
        (_folder, _memoryLimit) = (folder, memoryLimit);
        Client = new HttpClient
        {
            BaseAddress = new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}")),
            Timeout = requestLimit,
        };
        _process = new Process { StartInfo = start };
        _process.OutputDataReceived += Keep;
        _process.ErrorDataReceived += Keep;
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        _watching = WatchAsync();
    }

    public HttpClient Client { get; }

    /// <summary>Completes when the program has ended, by itself or by the guard.</summary>
    public Task Ended => _process.WaitForExitAsync(CancellationToken.None);

    /// <summary>Everything the program has written so far.</summary>
    public string Log
    {
        get
        {
            lock (_log)
            {
                return _log.ToString();
            }
        }
    }

    /// <summary>Starts the program and waits until it is ready.</summary>
    /// <param name="requestLimit">A request that takes longer fails the test.</param>
    public static async Task<GuardedServer> StartAsync(
        string? document,
        TimeSpan requestLimit,
        long memoryLimit = DefaultMemoryLimit,
        bool waitUntilReady = true
    )
    {
        var folder = Directory.CreateTempSubdirectory("mapvolt-acceptance-").FullName;
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "mapvolt"))
        {
            ArgumentList =
            {
                "serve",
                "--listen",
                string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{port}"),
                "--data-dir",
                Path.Combine(folder, "data"),
            },
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (document is not null)
        {
            var file = Path.Combine(folder, "mapvolt.yaml");
            await File.WriteAllTextAsync(file, document);
            start.ArgumentList.Add("--config");
            start.ArgumentList.Add(file);
        }
        var server = new GuardedServer(start, port, folder, memoryLimit, requestLimit);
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

    /// <summary>Sends a request. If the program dies or does not answer in time, the test fails and says which.</summary>
    public async Task<HttpResponseMessage> GetAsync(MapQuery query)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            return await Client.GetAsync(query.ToString(), TestContext.Current.CancellationToken);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            Assert.Fail($"No answer after {watch.Elapsed.TotalSeconds:F1} s, {State()} Request: {query}\n{Log}");
            throw;
        }
    }

    /// <summary>Waits for a line of the log, because a line may be written after the answer has been sent.</summary>
    public async Task UntilLoggedAsync(Predicate<string> fits, TimeSpan limit, string expectation)
    {
        var watch = Stopwatch.StartNew();
        while (!Log.Split('\n').Any(line => fits(line)))
        {
            Assert.True(watch.Elapsed < limit, $"{expectation}. The log:\n{Log}");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _stopping.CancelAsync();
        await _watching;
        Kill();
        await _process.WaitForExitAsync(CancellationToken.None);
        _stopping.Dispose();
        _process.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private async Task UntilReadyAsync()
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            Assert.False(_process.HasExited, $"The program ended before it was ready:\n{Log}");
            Assert.True(watch.Elapsed < StartLimit, $"The program was not ready after {StartLimit}:\n{Log}");
            try
            {
                using var answer = await Client.GetAsync("/health/ready");
                if (answer.StatusCode == HttpStatusCode.OK)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // The port is not open yet.
            }
            await Task.Delay(50);
        }
    }

    private async Task WatchAsync()
    {
        while (!_stopping.IsCancellationRequested && !_process.HasExited)
        {
            var used = MemoryInUse();
            if (used > _memoryLimit)
            {
                _stoppedBecause = $"the guard stopped the program, because it held {used / 1_000_000} MB.";
                Kill();
                return;
            }
            await Task.Delay(10);
        }
    }

    private long MemoryInUse()
    {
        try
        {
            _process.Refresh();
            return _process.WorkingSet64;
        }
        catch (InvalidOperationException)
        {
            return 0; // the program ended between the check and this line
        }
    }

    private string State() =>
        _stoppedBecause
        ?? (_process.HasExited ? $"the program ended with code {_process.ExitCode}." : "the program runs.");

    private void Kill()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
        }
    }

    private void Keep(object _, DataReceivedEventArgs line)
    {
        if (line.Data is not null)
        {
            lock (_log)
            {
                _log.Append(line.Data).Append('\n');
            }
        }
    }
}
