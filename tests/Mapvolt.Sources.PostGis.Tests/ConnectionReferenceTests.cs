using System.Diagnostics;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// What stands behind <c>file:</c> is read inside a server that serves maps. A pipe has no end until somebody writes, and a
/// device may have none at all. Both say that their length is 0.
/// </summary>
public sealed class ConnectionReferenceTests
{
    private static readonly TimeSpan _soon = TimeSpan.FromSeconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<string?> ResolveAsync(string path) =>
        Task.Run(() => ConnectionReference.Resolve("file:" + path), Ct).WaitAsync(_soon, Ct);

    [Fact]
    public async Task A_pipe_is_no_connection_and_is_not_waited_for()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no such pipe.");
        var folder = Directory.CreateTempSubdirectory("mapvolt-pipe-").FullName;
        var pipe = Path.Combine(folder, "connection");
        using (var make = Process.Start("mkfifo", [pipe]))
        {
            await make.WaitForExitAsync(Ct);
            Assert.Equal(0, make.ExitCode);
        }
        try
        {
            Assert.Null(await ResolveAsync(pipe));
        }
        finally
        {
            // Whoever still waits for a writer gets one, and with it the end. For both ends, so this does not wait itself.
            using (new FileStream(pipe, FileMode.Open, FileAccess.ReadWrite)) { }
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("/dev/null")]
    [InlineData("/dev/zero")]
    public async Task A_device_is_no_connection(string device)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no such device.");
        Assert.Null(await ResolveAsync(device));
    }

    [Theory]
    [InlineData("Host=a;Database=b\n", "Host=a;Database=b")]
    [InlineData("", null)]
    public async Task A_file_gives_its_text_and_an_empty_one_nothing(string text, string? expected)
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, text, Ct);
            Assert.Equal(expected, await ResolveAsync(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task A_file_that_is_too_large_or_missing_gives_nothing()
    {
        var file = Path.GetTempFileName();
        await File.WriteAllTextAsync(file, new string('a', 64 * 1024 + 1), Ct);
        Assert.Null(await ResolveAsync(file));
        File.Delete(file);
        Assert.Null(await ResolveAsync(file));
        Assert.Null(await ResolveAsync(Path.GetTempPath()));
    }
}
