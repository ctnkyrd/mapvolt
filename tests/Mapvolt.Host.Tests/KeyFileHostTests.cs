using System.Diagnostics;

namespace Mapvolt.Host.Tests;

/// <summary>
/// Design of authentication, section 4: the first snapshot waits for the first result of the file of keys, at most
/// 10 s. A named pipe without a writer is a read that hangs, as on a network file system that does not answer.
/// </summary>
public sealed class KeyFileHostTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mapvolt-keys-host-").FullName;

    private string Pipe()
    {
        var pipe = Path.Combine(_folder, "keys");
        using var make = Process.Start("mkfifo", [pipe]);
        make.WaitForExit();
        Assert.Equal(0, make.ExitCode);
        return pipe;
    }

    private static async Task<long> ReadyAfterAsync(HostProcess host, TimeSpan limit, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < limit)
        {
            using var answer = await host.Client.GetAsync("/health/ready", ct);
            if (answer.IsSuccessStatusCode)
            {
                return clock.ElapsedMilliseconds;
            }
            Assert.Equal(503, (int)answer.StatusCode);
            await Task.Delay(20, ct);
        }
        return -1;
    }

    [Fact]
    public async Task The_server_answers_503_until_the_first_result_and_is_ready_right_after_it()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Named pipes as on Unix.");
        var ct = TestContext.Current.CancellationToken;
        var pipe = Pipe();
        var content = Path.Combine(_folder, "content");
        await File.WriteAllTextAsync(content, KeyRig.Content(), ct);
        await using var host = await HostProcess.StartAsync(
            "version: 1\n",
            new Dictionary<string, string> { [KeyFile.Variable] = pipe },
            untilReady: false
        );

        Assert.Equal(-1, await ReadyAfterAsync(host, TimeSpan.FromSeconds(1), ct));

        // A writer gives the content to each read from now on.
        using var writer = Process.Start(
            "/bin/sh",
            ["-c", "while :; do cat \"$1\" > \"$2\"; done", "sh", content, pipe]
        );
        try
        {
            var after = await ReadyAfterAsync(host, TimeSpan.FromSeconds(3), ct);
            Assert.True(after >= 0, $"Not ready 3 s after the file could be read. Output:\n{host.Output}");
        }
        finally
        {
            writer.Kill(entireProcessTree: true);
            await writer.WaitForExitAsync(ct);
        }
    }

    [Fact]
    public async Task A_read_that_hangs_holds_the_start_for_10_s_at_most()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Named pipes as on Unix.");
        var ct = TestContext.Current.CancellationToken;
        var clock = Stopwatch.StartNew();
        await using var host = await HostProcess.StartAsync(
            "version: 1\n",
            new Dictionary<string, string> { [KeyFile.Variable] = Pipe() },
            untilReady: false
        );

        var after = await ReadyAfterAsync(host, TimeSpan.FromSeconds(14) - clock.Elapsed, ct);

        Assert.True(after >= 0, $"Not ready 14 s after the start. Output:\n{host.Output}");
        Assert.True(
            clock.Elapsed > TimeSpan.FromSeconds(9),
            $"Ready after {clock.Elapsed}, before the result or 10 s."
        );
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
