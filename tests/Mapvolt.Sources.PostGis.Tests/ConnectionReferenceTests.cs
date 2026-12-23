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
    [InlineData("\uFEFFHost=a;Database=b", "Host=a;Database=b")] // the mark at the start of a file of Windows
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
        await File.WriteAllTextAsync(file, new string('a', 64 * 1024), Ct);
        Assert.Equal(64 * 1024, (await ResolveAsync(file))?.Length);
        await File.WriteAllTextAsync(file, new string('a', 64 * 1024 + 1), Ct);
        Assert.Null(await ResolveAsync(file));
        File.Delete(file);
        Assert.Null(await ResolveAsync(file));
        Assert.Null(await ResolveAsync(Path.GetTempPath()));
    }

    /// <summary>
    /// A secret that Kubernetes mounts: <c>password</c> is a link to <c>..data/password</c>, and <c>..data</c> is a link
    /// to a folder with the date.
    /// </summary>
    [Fact]
    public async Task A_mounted_secret_is_read_through_its_two_links()
    {
        using var folder = new LinkFolder();
        folder.Write("..2026_12_23_10_00_00.1/password", "Host=a;Database=b\n");
        Directory.CreateSymbolicLink(folder.File("..data"), "..2026_12_23_10_00_00.1");
        System.IO.File.CreateSymbolicLink(folder.File("password"), "..data/password");

        Assert.Equal("Host=a;Database=b", await ResolveAsync(folder.File("password")));
    }

    /// <summary>The system counts <c>..</c> from the folder that it is, not from the name that led to it.</summary>
    [Fact]
    public async Task A_link_below_a_linked_folder_leads_where_the_system_goes()
    {
        using var folder = new LinkFolder();
        folder.Write("real/secrets/city", "Host=a;Database=b");
        Directory.CreateDirectory(folder.File("real/config"));
        System.IO.File.CreateSymbolicLink(folder.File("real/config/city"), "../secrets/city");
        Directory.CreateSymbolicLink(folder.File("seen"), folder.File("real/config"));

        Assert.Equal("Host=a;Database=b", await ResolveAsync(folder.File("seen/city")));
    }

    [Fact]
    public async Task A_link_to_a_pipe_is_no_connection_and_is_not_waited_for()
    {
        using var folder = new LinkFolder();
        var pipe = folder.File("pipe");
        using (var make = Process.Start("mkfifo", [pipe]))
        {
            await make.WaitForExitAsync(Ct);
            Assert.Equal(0, make.ExitCode);
        }
        System.IO.File.CreateSymbolicLink(folder.File("connection"), "pipe");
        try
        {
            Assert.Null(await ResolveAsync(folder.File("connection")));
        }
        finally
        {
            using (new FileStream(pipe, FileMode.Open, FileAccess.ReadWrite)) { }
        }
    }

    [Theory]
    [InlineData("/dev/zero")]
    [InlineData("large")]
    [InlineData("nothing")]
    [InlineData("connection")] // itself: a link without an end
    public async Task A_link_to_what_is_no_connection_gives_nothing(string target)
    {
        using var folder = new LinkFolder();
        folder.Write("large", new string('a', 64 * 1024 + 1));
        System.IO.File.CreateSymbolicLink(folder.File("connection"), target);

        Assert.Null(await ResolveAsync(folder.File("connection")));
    }

    /// <summary>A folder of its own for links. Without one on Windows, where a test cannot make them.</summary>
    private sealed class LinkFolder : IDisposable
    {
        private readonly string _path;

        public LinkFolder()
        {
            Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows needs a right of its own for links.");
            _path = Directory.CreateTempSubdirectory("mapvolt-links-").FullName;
        }

        public string File(string name) => Path.Combine(_path, name);

        public void Write(string name, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File(name))!);
            System.IO.File.WriteAllText(File(name), text);
        }

        public void Dispose() => Directory.Delete(_path, recursive: true);
    }
}
