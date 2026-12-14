using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Mapvolt.Config.Tests;

/// <summary>The program <c>Mapvolt.Revisions.Worker</c> as a second process. Disposing kills it.</summary>
internal sealed class RevisionWorker : IDisposable
{
    /// <summary>Not a wait: only a worker that hangs reaches it, and then the test fails.</summary>
    private static readonly TimeSpan Hangs = TimeSpan.FromSeconds(30);

    private readonly Process _process;
    private readonly Task<string> _errors;

    private RevisionWorker(Process process)
    {
        _process = process;
        _errors = process.StandardError.ReadToEndAsync();
    }

    public int ExitCode => _process.ExitCode;

    public static RevisionWorker Start(
        string mode,
        string directory,
        string[]? more = null,
        bool lockingOff = false,
        int? heapMegabytes = null
    )
    {
        var start = new ProcessStartInfo(DotNet())
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Mapvolt.Revisions.Worker.dll"));
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(directory);
        foreach (var argument in more ?? [])
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment.Remove("DOTNET_SYSTEM_IO_DISABLEFILELOCKING");
        if (lockingOff)
        {
            start.Environment["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"] = "1";
        }

        if (heapMegabytes is { } megabytes)
        {
            // The runtime reads this number as hexadecimal.
            start.Environment["DOTNET_GCHeapHardLimit"] = (megabytes * 1024L * 1024L).ToString(
                "x",
                System.Globalization.CultureInfo.InvariantCulture
            );
        }

        return new RevisionWorker(Process.Start(start)!);
    }

    /// <summary>The next line the worker says. Fails with its error text if it ended instead.</summary>
    public async Task<string> NextLineAsync()
    {
        var line = await _process
            .StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken)
            .AsTask()
            .WaitAsync(Hangs, TestContext.Current.CancellationToken);
        if (line is null)
        {
            Assert.Fail($"The worker ended by itself. {await ErrorsAsync()}");
        }

        return line;
    }

    /// <summary>Ends the process at once. On Unix this is SIGKILL: no handler and no <c>finally</c> runs.</summary>
    public void Kill()
    {
        _process.Kill();
        Assert.True(_process.WaitForExit(Hangs), "The worker is still there after the kill.");
    }

    /// <summary>The complete lines that were written before the end and not read yet.</summary>
    public async Task<string[]> RestAsync()
    {
        var rest = await _process
            .StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken)
            .WaitAsync(Hangs, TestContext.Current.CancellationToken);
        return rest[..(rest.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    public Task<string> ErrorsAsync() => _errors.WaitAsync(Hangs, TestContext.Current.CancellationToken);

    public void Dispose()
    {
        _process.Kill();
        _process.WaitForExit(Hangs);
        _process.Dispose();
    }

    /// <summary>The program that runs this test, so that the worker gets the same .NET version.</summary>
    private static string DotNet() =>
        Path.GetFullPath(
            Path.Combine(
                RuntimeEnvironment.GetRuntimeDirectory(),
                "..",
                "..",
                "..",
                OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"
            )
        );
}
