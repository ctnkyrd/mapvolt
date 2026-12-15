using System.Diagnostics;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A path of keys that is no regular file, such as a named pipe, is refused at once and
/// never holds the start. The wait of the first snapshot for the first result is tested with the loader
/// (<see cref="KeyFileHardeningTests"/>), because no regular file can make a read hang.
/// </summary>
public sealed class KeyFileHostTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mapvolt-keys-host-").FullName;

    /// <summary>A named pipe without a writer: opening it to read waits until a writer comes.</summary>
    internal static string Pipe(string folder)
    {
        var pipe = Path.Combine(folder, "keys");
        using var make = Process.Start("mkfifo", [pipe]);
        make.WaitForExit();
        Assert.Equal(0, make.ExitCode);
        return pipe;
    }

    /// <summary>Lets a reader that waits on the pipe go, so that no thread of the tests stays behind.</summary>
    internal static void Release(string pipe) =>
        Task.Run(() => new FileStream(pipe, FileMode.Open, FileAccess.Write).Dispose()).Wait(TimeSpan.FromSeconds(2));

    private static async Task<string> StatusAsync(HostProcess host, CancellationToken ct)
    {
        using var answer = await host.Client.GetAsync("/health/ready", ct);
        Assert.Equal(200, (int)answer.StatusCode);
        return await answer.Content.ReadAsStringAsync(ct);
    }

    [Fact]
    public async Task A_named_pipe_is_refused_at_once_and_a_file_that_replaces_it_brings_the_server_back_to_ready()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Named pipes as on Unix.");
        var ct = TestContext.Current.CancellationToken;
        var pipe = Pipe(_folder);
        var clock = Stopwatch.StartNew();
        await using var host = await HostProcess.StartAsync(
            "version: 1\n",
            new Dictionary<string, string> { [KeyFile.Variable] = pipe }
        );
        // The host process ends with the test, and with it a read that might still wait on the pipe.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(9), $"The start waited {clock.Elapsed} for the pipe.");
        Assert.Equal("{\"status\":\"degraded\"}", await StatusAsync(host, ct));

        var file = Path.Combine(_folder, "keys.new");
        await File.WriteAllTextAsync(file, KeyRig.Content(), ct);
        File.Move(file, pipe, overwrite: true);
        clock.Restart();
        while (await StatusAsync(host, ct) != "{\"status\":\"ready\"}")
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), "Not ready 3 s after a file replaced the pipe.");
            await Task.Delay(20, ct);
        }
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
