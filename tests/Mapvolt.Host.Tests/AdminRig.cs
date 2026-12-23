using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Mapvolt.Config.Tests;

namespace Mapvolt.Host.Tests;

/// <summary>What a command left behind: its exit code, the bytes of standard output, and the error stream.</summary>
internal sealed record Ran(int Code, byte[] Bytes, string Error)
{
    public string Text => Encoding.UTF8.GetString(Bytes);
}

/// <summary>
/// One data directory, the server on it and the commands for it. The commands run in their own process and find the
/// directory by the variable, so the commands that they print have no option. Two variables of <c>serve</c> that would
/// stop it do not concern them.
/// </summary>
internal sealed class AdminRig : IDisposable
{
    /// <summary>The most bytes that the path of a data directory may have for a socket.</summary>
    public static int MostBytes => OperatingSystem.IsMacOS() ? 90 : 94;

    public const string StartIt =
        "Start the server, with the same --data-dir or MAPVOLT_DATA_DIR. In a container, run this command inside it with "
        + "docker exec. If the log of the server says \"Commands cannot reach this server\", the reason stands there.\n"
        + "A server that was started with --config takes no commands: see \"From --config to revisions\" in the README.\n";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public AdminRig() => Data = Folder.Path;

    public RevisionFolder Folder { get; } = new();

    /// <summary>The data directory: the temporary folder itself, or a folder that a test makes below it.</summary>
    public string Data { get; set; }

    public string Admin => Path.Combine(Data, "admin");
    public string Socket => Path.Combine(Data, "admin", "socket");

    public void Dispose() => Folder.Dispose();

    /// <summary>Makes a folder with this name the data directory, with what is stored so far.</summary>
    public void MoveTo(string name)
    {
        Data = Folder.File(name);
        Directory.CreateDirectory(Data);
        foreach (var entry in new[] { "active", "revisions" })
        {
            Directory.Move(Folder.File(entry), Path.Combine(Data, entry));
        }
    }

    public static string NoServer(string data) =>
        $"mapvolt: No running server answers for the data directory {data}. Nothing was changed.\n{StartIt}";

    public static string TooLong(string data) =>
        $"the path of the data directory is too long for a socket ({Encoding.UTF8.GetByteCount(data)} bytes, at most "
        + $"{MostBytes}). Use a shorter one with --data-dir or MAPVOLT_DATA_DIR";

    public Task<HostProcess> ServeAsync(
        IReadOnlyDictionary<string, string>? environment = null,
        bool untilReady = true,
        string? shell = null
    ) => HostProcess.StartWithAsync(["--data-dir", Data], environment, untilReady, shell);

    /// <summary>Runs a command of the program to its end.</summary>
    public Task<Ran> RunAsync(params string[] args) => RunAsync(null, args);

    public Task<Ran> RunAsync(IReadOnlyDictionary<string, string>? environment, params string[] args) =>
        RunAsync(Path.Combine(AppContext.BaseDirectory, "mapvolt"), args, environment);

    public Task<Ran> RunAsync(string file, string[] args, IReadOnlyDictionary<string, string>? environment = null) =>
        EndAsync(Start(file, args, environment));

    /// <summary>Starts a command, for a test that does something while it runs. <see cref="EndAsync"/> waits for it.</summary>
    public Process Start(string file, string[] args, IReadOnlyDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo(file, args)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["MAPVOLT_DATA_DIR"] = Data;
        start.Environment["MAPVOLT_CONFIG"] = "/nowhere/mapvolt.yaml";
        start.Environment["MAPVOLT_LISTEN"] = "no address";
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }
        return Process.Start(start)!;
    }

    /// <param name="input">What the command finds on standard input. A command that ends early need not read it.</param>
    public static async Task<Ran> EndAsync(Process started, byte[]? input = null)
    {
        using var process = started;
        try
        {
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(input ?? [], Ct);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // It has ended.
            }
            using var output = new MemoryStream();
            var error = process.StandardError.ReadToEndAsync(Ct);
            await process.StandardOutput.BaseStream.CopyToAsync(output, Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
            await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            return new Ran(process.ExitCode, output.ToArray(), await error);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    /// <summary>The command did its work: exit code 0 and nothing on the error stream. Returns standard output.</summary>
    public async Task<string> AnswerAsync(params string[] args)
    {
        var ran = await RunAsync(args);
        Assert.Equal((0, ""), (ran.Code, ran.Error));
        return ran.Text;
    }

    /// <summary>The command failed: exit code 1 and not one byte on standard output. Returns the error stream.</summary>
    public async Task<string> FailsAsync(params string[] args)
    {
        var ran = await RunAsync(args);
        Assert.Equal((1, ""), (ran.Code, ran.Text));
        return ran.Error;
    }

    public async Task<Socket> ConnectAsync()
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(Socket), Ct);
        return socket;
    }

    /// <summary>Asks the server without the program. The client follows no redirect.</summary>
    public HttpClient Http() =>
        new(
            new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                ConnectCallback = async (_, _) => new NetworkStream(await ConnectAsync(), ownsSocket: true),
            }
        )
        {
            BaseAddress = new Uri("http://mapvolt"),
            Timeout = TimeSpan.FromSeconds(30),
        };

    /// <summary>Sends the text and reads until the server closes, at most half a minute.</summary>
    public async Task<string> SendAsync(string request)
    {
        using var socket = await ConnectAsync();
        return await SendAsync(socket, request);
    }

    public static async Task<string> SendAsync(Socket socket, string request)
    {
        await using var stream = new NetworkStream(socket);
        var answer = new MemoryStream();
        // It may be refused before all of it is sent. The answer is there all the same, so this waits and does not throw.
        await Task.WhenAny(stream.WriteAsync(Encoding.ASCII.GetBytes(request), Ct).AsTask());
        try
        {
            await stream.CopyToAsync(answer, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }
        catch (IOException)
        {
            // Closed while something was still on its way.
        }
        return Encoding.UTF8.GetString(answer.ToArray());
    }
}
