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
    private readonly StringBuilder _error = new();
    private readonly string _folder;

    private readonly TaskCompletionSource<int> _port = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="args">What follows <c>serve</c>, besides the address.</param>
    /// <param name="shell">What a shell does before it becomes the program, for example <c>umask 0</c>.</param>
    private HostProcess(
        string[] args,
        IReadOnlyDictionary<string, string>? environment,
        string folder,
        string? shell = null
    )
    {
        _folder = folder;
        var program = Path.Combine(AppContext.BaseDirectory, "mapvolt");
        string[] all = ["serve", .. args, "--listen", "127.0.0.1:0"];
        var start = new ProcessStartInfo(
            shell is null ? program : "/bin/sh",
            shell is null ? all : ["-c", shell + "; exec \"$0\" \"$@\"", program, .. all]
        )
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment.Remove("MAPVOLT_CONFIG");
        start.Environment.Remove("MAPVOLT_DATA_DIR");
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }
        _process = new Process { StartInfo = start };
        // From before the start: no line is lost and every append holds the lock.
        _process.OutputDataReceived += (_, line) => Collect(line.Data, isError: false);
        _process.ErrorDataReceived += (_, line) => Collect(line.Data, isError: true);
    }

    public HttpClient Client { get; private set; } = null!;

    public int Port { get; private set; }

    /// <summary>The document, as the command line names it.</summary>
    public string File { get; private init; } = "";

    /// <summary>The number of the process, to look at it from outside.</summary>
    public int Id => _process.Id;

    /// <summary>The exit code, once <see cref="StopAsync"/> has returned.</summary>
    public int ExitCode => _process.ExitCode;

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
        var folder = NewFolder();
        var file = Path.Combine(folder, place);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await System.IO.File.WriteAllTextAsync(file, document);
        string[] args = ["--config", file, "--data-dir", Path.Combine(folder, "data")];
        return await StartAsync(new HostProcess(args, environment, folder) { File = file }, untilReady);
    }

    /// <summary>Starts the program with these arguments after <c>serve</c>, in a folder of its own.</summary>
    public static Task<HostProcess> StartWithAsync(
        string[] args,
        IReadOnlyDictionary<string, string>? environment = null,
        bool untilReady = true,
        string? shell = null
    ) => StartAsync(new HostProcess(args, environment, NewFolder(), shell), untilReady);

    /// <summary>
    /// A start that must be refused. The program has to end by itself with exit code 1 before it opens a port. Returns
    /// its error stream; nothing is on standard output.
    /// </summary>
    public static async Task<string> RefusedAsync(
        string[] args,
        IReadOnlyDictionary<string, string>? environment = null
    )
    {
        await using var host = new HostProcess(args, environment, NewFolder());
        var error = await Assert.ThrowsAsync<TimeoutException>(() => host.RunAsync(untilReady: false));
        Assert.True(host._process.HasExited, error.Message);
        await host._process.WaitForExitAsync(); // until both streams are read
        Assert.Equal((1, host._error.ToString()), (host.ExitCode, host.Output));
        return host.Output;
    }

    /// <summary>Starts the program and ends it with SIGKILL after this time, however far its start is then.</summary>
    public static async Task KilledAsync(string[] args, IReadOnlyDictionary<string, string> environment, TimeSpan after)
    {
        await using var host = new HostProcess(args, environment, NewFolder());
        host.Begin();
        await Task.Delay(after);
        Assert.False(host._process.HasExited, host.Output);
        await host.KillAsync();
    }

    private static string NewFolder() => Directory.CreateTempSubdirectory("mapvolt-host-process-").FullName;

    private static async Task<HostProcess> StartAsync(HostProcess host, bool untilReady)
    {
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

    private void Begin()
    {
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    private async Task RunAsync(bool untilReady)
    {
        Begin();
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

    /// <summary>
    /// Ends the program with SIGKILL, which it cannot see coming. It has no children, and to look for some first takes so
    /// long that the program could finish what the kill is meant to hit.
    /// </summary>
    public async Task KillAsync()
    {
        _process.Kill();
        await _process.WaitForExitAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Client?.Dispose();
        if (!_process.HasExited)
        {
            await KillAsync();
        }
        _process.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private void Collect(string? line, bool isError)
    {
        if (line is null)
        {
            return;
        }
        lock (_output)
        {
            _output.Append(line).Append('\n');
            _ = isError ? _error.Append(line).Append('\n') : null;
        }
        if (Listening().Match(line) is { Success: true } found)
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
