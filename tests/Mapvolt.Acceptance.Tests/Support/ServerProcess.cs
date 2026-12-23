using System.Diagnostics;
using System.Text;

namespace Mapvolt.Acceptance.Tests.Support;

/// <summary>What the built program <c>mapvolt</c> did, for the cases in which it must end by itself.</summary>
public sealed record ServerProcess(int? ExitCode, string Output)
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Runs <c>mapvolt serve --config</c> with the document until the program ends or the text
    /// <paramref name="until"/> appears. A program that opens its port in spite of an error is stopped at once, and
    /// <see cref="ExitCode"/> is null then.
    /// </summary>
    public static async Task<ServerProcess> ServeAsync(
        string document,
        IReadOnlyDictionary<string, string>? environment = null,
        Func<string, bool>? until = null
    )
    {
        var folder = Directory.CreateTempSubdirectory("mapvolt-acceptance-").FullName;
        try
        {
            var file = Path.Combine(folder, "mapvolt.yaml");
            await File.WriteAllTextAsync(file, document);
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "mapvolt"))
            {
                ArgumentList =
                {
                    "serve",
                    "--config",
                    file,
                    "--data-dir",
                    Path.Combine(folder, "data"),
                    "--listen",
                    "127.0.0.1:0",
                },
                WorkingDirectory = folder,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var (name, value) in environment ?? new Dictionary<string, string>())
            {
                start.Environment[name] = value;
            }
            return await RunAsync(
                start,
                until ?? (text => text.Contains("Now listening on", StringComparison.Ordinal))
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task<ServerProcess> RunAsync(ProcessStartInfo start, Func<string, bool> until)
    {
        using var process = new Process { StartInfo = start };
        using var limit = new CancellationTokenSource(Limit);
        var output = new StringBuilder();
        void Read(object _, DataReceivedEventArgs line)
        {
            if (line.Data is null)
            {
                return;
            }
            lock (output)
            {
                output.Append(line.Data).Append('\n');
                if (until(output.ToString()))
                {
                    limit.Cancel();
                }
            }
        }
        process.OutputDataReceived += Read;
        process.ErrorDataReceived += Read;
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        int? exitCode = null;
        try
        {
            await process.WaitForExitAsync(limit.Token);
            exitCode = process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }
        lock (output)
        {
            return new ServerProcess(exitCode, output.ToString());
        }
    }
}
