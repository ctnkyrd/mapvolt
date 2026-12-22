using Mapvolt.Config;
using Mapvolt.Config.Tests;
using static Mapvolt.Host.Tests.StartTexts;

namespace Mapvolt.Host.Tests;

/// <summary>
/// How a start uses the directory of revisions: not at all with a document, and alone without one. Every server gets a
/// directory below a temporary folder.
/// </summary>
[Trait("Package", "Start")]
public sealed class DataDirectoryTests : IDisposable
{
    private const UnixFileMode Folder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode File = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly RevisionFolder _folder = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Data => _folder.Path;

    public void Dispose() => _folder.Dispose();

    /// <summary>Everything below the temporary folder. The lock cannot be read while somebody holds it.</summary>
    private string[] Names() =>
        [.. Directory.GetFileSystemEntries(Data, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)];

    private string Document()
    {
        _folder.Write("documents/mapvolt.yaml", "version: 1\n");
        return _folder.File("documents/mapvolt.yaml");
    }

    /// <summary>
    /// The number says that nothing of this is stored. The directory may be missing, hold a revision that was never
    /// activated, be closed to this user, or be in use by another server: a document does not need it.
    /// </summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("stored")]
    [InlineData("closed")]
    [InlineData("in use")]
    public async Task A_document_is_revision_0_and_leaves_the_directory_alone(string what)
    {
        var document = Document();
        var data = _folder.File("data");
        var folder = what == "missing" ? null : Directory.CreateDirectory(data);
        using var holder = what is "stored" or "in use" ? RevisionFolder.Writer(new RevisionStore(data)) : null;
        if (what == "stored")
        {
            _ = _folder.Store(holder!, "never active");
            holder!.Dispose();
        }
        if (what == "closed" && !OperatingSystem.IsWindows())
        {
            Assert.False(Environment.IsPrivilegedProcess, "Run this test as a normal user: root may read everything.");
            System.IO.File.SetUnixFileMode(data, UnixFileMode.None);
        }
        var before = what == "closed" ? [] : Names();

        await using (var host = await HostProcess.StartWithAsync(["--config", document, "--data-dir", data]))
        {
            Assert.Equal("0", (await GetAsync(host.Client, AccessHost.WmsCapabilities)).Revision);
            await host.StopAsync();
            Assert.Equal(0, host.ExitCode);
            Assert.Contains(
                "Configuration loaded: 0 layers, revision 0. The server is ready.\n",
                host.Output,
                StringComparison.Ordinal
            );
            Assert.DoesNotContain(data, host.Output, StringComparison.Ordinal);
        }

        if (what == "closed" && !OperatingSystem.IsWindows())
        {
            System.IO.File.SetUnixFileMode(data, Folder);
            Assert.Empty(folder!.EnumerateFileSystemInfos());
            return;
        }
        Assert.Equal(before, Names());
    }

    /// <summary>Otherwise an old file would be served while the store says something else.</summary>
    [Fact]
    public async Task A_document_is_refused_where_a_revision_is_active()
    {
        var document = Document();
        _folder.ApplyMany("one");
        var before = _folder.Content();

        Assert.Equal(HoldsRevisions(Data), Refused("--config", document, "--data-dir", Data));
        var variables = new Dictionary<string, string>
        {
            ["MAPVOLT_CONFIG"] = document,
            ["MAPVOLT_DATA_DIR"] = Data + "/documents/..",
        };
        Assert.Equal(HoldsRevisions(Data) + "\n", await HostProcess.RefusedAsync([], variables));
        using (RevisionFolder.Writer(_folder.Open()))
        {
            Assert.Equal(HoldsRevisions(Data), Refused("--config", document, "--data-dir", Data));
        }
        Assert.Equal(before, _folder.Content());

        _folder.Write("active", "x"); // nobody knows what is active, but something was
        Assert.Equal(HoldsRevisions(Data), Refused("--config", document, "--data-dir", Data));
    }

    [Fact]
    public async Task A_new_directory_is_made_and_locked_and_the_server_is_ready_without_layers()
    {
        var data = _folder.File("new/data");
        for (var start = 1; start <= 2; start++) // the second one finds the directory of the first
        {
            await using var host = await HostProcess.StartWithAsync(["--data-dir", data], untilReady: false);

            Assert.Equal((200, """{"status":"ready"}""", "none"), await GetAsync(host.Client, "/health/ready")); // at once
            Assert.Equal("0", (await GetAsync(host.Client, AccessHost.WmsCapabilities)).Revision);
            Assert.Contains("No layers yet", (await GetAsync(host.Client, "/")).Text, StringComparison.Ordinal);
            Assert.Equal(Held(data), Refused("--data-dir", data));
            await host.StopAsync();
            Assert.Equal(0, host.ExitCode);
            Assert.Single(
                Logged(host.Output, "info"),
                $"Revisions: {data}. No revision is active yet, so the server has no layers."
            );
            Assert.Equal(0, new FileInfo(Path.Combine(data, "lock")).Length);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(Folder, System.IO.File.GetUnixFileMode(data));
                Assert.Equal(File, System.IO.File.GetUnixFileMode(Path.Combine(data, "lock")));
            }
        }
    }
}
