using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The built program in its own process, with its own environment variables. A variable of this process would leak
/// into the hosts that other tests start at the same time.
/// </summary>
internal sealed partial class HostProcess : IAsyncDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly Process _process;
    private readonly StringBuilder _output = new();
    private readonly string _folder;

    private readonly TaskCompletionSource<int> _port = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private HostProcess(Process process, string folder, string file)
    {
        File = file;
        _process = process;
        _folder = folder;
        // One handler from before the start: no line is lost and every append holds the lock.
        process.OutputDataReceived += Collect;
        process.ErrorDataReceived += Collect;
    }

    public HttpClient Client { get; private set; } = null!;

    public int Port { get; private set; }

    /// <summary>The document, as the command line names it.</summary>
    public string File { get; }

    /// <summary>The number of the process, to look at it from outside.</summary>
    public int Id => _process.Id;

    /// <summary>Everything the program wrote so far, standard output and error together.</summary>
    public string Output
    {
        get
        {
            lock (_output)
            {
                return _output.ToString();
            }
        }
    }

    /// <param name="place">Where the document lies below the folder of this process.</param>
    public static async Task<HostProcess> StartAsync(
        string document,
        IReadOnlyDictionary<string, string> environment,
        bool untilReady = true,
        string place = "mapvolt.yaml"
    )
    {
        var folder = Directory.CreateTempSubdirectory("mapvolt-host-process-").FullName;
        var file = Path.Combine(folder, place);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await System.IO.File.WriteAllTextAsync(file, document);
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "mapvolt"))
        {
            ArgumentList = { "serve", "--config", file, "--listen", "127.0.0.1:0" },
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }
        var host = new HostProcess(new Process { StartInfo = start }, folder, file);
        try
        {
            await host.RunAsync(untilReady);
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
        return host;
    }

    private async Task RunAsync(bool untilReady)
    {
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        var first = await Task.WhenAny(_port.Task, _process.WaitForExitAsync(), Task.Delay(Limit));
        if (first != _port.Task)
        {
            throw new TimeoutException($"The program did not listen. Its output:\n{Output}");
        }
        Port = await _port.Task;
        Client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{Port}"), Timeout = Limit };
        if (untilReady)
        {
            await UntilReadyAsync();
        }
    }

    /// <summary>
    /// Sends the bytes on a connection of their own and reads what comes back, until the server closes the connection
    /// or a few seconds are over (a server may wait for the rest of a request that is only half broken).
    /// </summary>
    public async Task<string> SendRawAsync(string request, CancellationToken cancellation)
    {
        using var socket = new TcpClient();
        await socket.ConnectAsync("127.0.0.1", Port, cancellation);
        var stream = socket.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), cancellation);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        wait.CancelAfter(TimeSpan.FromSeconds(3));
        var answer = new StringBuilder();
        var buffer = new byte[4096];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer, wait.Token)) > 0)
            {
                answer.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            // The time is over.
        }
        return answer.ToString();
    }

    /// <summary>Waits until the program has written this, and returns everything so far.</summary>
    public async Task<string> UntilWrittenAsync(string text)
    {
        for (var end = DateTime.UtcNow + Limit; !Output.Contains(text, StringComparison.Ordinal); await Task.Delay(20))
        {
            Assert.True(DateTime.UtcNow < end, $"The program did not write \"{text}\". Its output:\n{Output}");
        }
        return Output;
    }

    /// <summary>
    /// Asks the program to stop as a service manager does and returns what it wrote until its end. Not with SIGINT: a
    /// shell starts its background jobs with SIGINT ignored, and the program inherits that.
    /// </summary>
    public async Task<string> StopAsync()
    {
        if (!_process.HasExited)
        {
            using var signal = Process.Start("kill", ["-TERM", _process.Id.ToString(CultureInfo.InvariantCulture)]);
            await signal!.WaitForExitAsync();
            using var limit = new CancellationTokenSource(Limit);
            await _process.WaitForExitAsync(limit.Token);
        }
        return Output;
    }

    public async ValueTask DisposeAsync()
    {
        Client?.Dispose();
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }
        _process.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private void Collect(object _, DataReceivedEventArgs line)
    {
        if (line.Data is null)
        {
            return;
        }
        lock (_output)
        {
            _output.Append(line.Data).Append('\n');
        }
        if (Listening().Match(line.Data) is { Success: true } found)
        {
            _port.TrySetResult(int.Parse(found.Groups[1].Value, CultureInfo.InvariantCulture));
        }
    }

    private async Task UntilReadyAsync()
    {
        var limit = DateTime.UtcNow + Limit;
        while (DateTime.UtcNow < limit)
        {
            try
            {
                using var answer = await Client.GetAsync("/health/ready");
                if (answer.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // Not yet.
            }
            await Task.Delay(20);
        }
        throw new TimeoutException($"The program was not ready. Its output:\n{Output}");
    }

    [GeneratedRegex(@"Now listening on: .*?127\.0\.0\.1:(\d+)")]
    private static partial Regex Listening();
}
