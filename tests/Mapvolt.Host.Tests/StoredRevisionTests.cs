using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Mapvolt.Testing;
using static Mapvolt.Host.Tests.StartTexts;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A server that starts from its directory serves the active revision, and nothing else: if that one cannot be read, it
/// lives, says so and serves no other. The files are written by hand, in the fixed format.
/// </summary>
[Trait("Package", "Start")]
public sealed class StoredRevisionTests : IClassFixture<WfsDatabase>, IDisposable
{
    private const string Damaged =
        "The file 'active' is damaged or missing, so it is not known which revision is live.";
    private const string Page =
        "<p>The active revision cannot be read, so this server serves no layers. The log of the server says why.</p>";

    private readonly RevisionFolder _folder = new();

    private string Data => _folder.Path;

    private string[] Arguments => ["--data-dir", Data];

    public void Dispose() => _folder.Dispose();

    private static string Document(string layer) => $$"""
        version: 1
        sources: { city: { type: postgis, connection: "env:START_TESTS_CITY" } }
        layers: { {{layer}}: { source: city, table: {{WfsDatabase.Schema}}.places } }
        """;

    private static string Map(string layer) =>
        "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&STYLES=&CRS=EPSG:3857&BBOX=2900000,4000000,5100000,5300000&WIDTH=64"
        + $"&HEIGHT=64&FORMAT=image/png&LAYERS={layer}";

    /// <summary>Two good revisions; the second one is active.</summary>
    private void StoreTwo()
    {
        _folder.WriteRevision(1, null, Document("first_layer"));
        _folder.WriteRevision(2, 1, Document("second_layer"));
        _folder.Write("active", "2\n");
    }

    [Fact]
    public async Task The_active_revision_is_served_until_the_server_ends()
    {
        StoreTwo();
        var before = _folder.Content();
        var variables = new Dictionary<string, string> { ["START_TESTS_CITY"] = TestDatabase.ConnectionString() };

        await using (var host = await HostProcess.StartWithAsync(Arguments, variables))
        {
            await ServesAsync(host, 2, "second_layer", "first_layer");
            Assert.Equal(before, _folder.Content());
            _folder.Write("active", "1\n"); // it is read once, at the start
            await ServesAsync(host, 2, "second_layer", "first_layer");

            var lines = Logged(host.Output, "info");
            var opened = Array.IndexOf(lines, $"Revisions: {Data}, active revision 2.");
            var loaded = Array.IndexOf(lines, "Configuration loaded: 1 layer, revision 2. The server is ready.");
            Assert.True(0 <= opened && opened < loaded, host.Output);
            await host.KillAsync();
        }

        await using var next = await HostProcess.StartWithAsync(Arguments, variables);
        await ServesAsync(next, 1, "first_layer", "second_layer");
    }

    /// <summary>A stored revision that nobody activated is not served, and the variable may be a relative path.</summary>
    [Fact]
    public async Task What_was_stored_and_never_activated_is_not_served()
    {
        using (var writer = RevisionFolder.Writer(_folder.Open()))
        {
            _folder.Store(writer, "one");
        }
        var relative = Path.GetRelativePath(Path.GetTempPath(), Data);
        var variables = new Dictionary<string, string> { ["MAPVOLT_DATA_DIR"] = Path.Combine("..", relative) };

        await using var host = await HostProcess.StartWithAsync([], variables);

        Assert.Equal("0", (await GetAsync(host.Client, AccessHost.WmsCapabilities)).Revision);
        Assert.Equal(Held(Data), Refused("--data-dir", Data));
        var line = Assert.Single(host.Output.Split('\n'), l => l.Contains(": Revisions: ", StringComparison.Ordinal));
        var shown = line.Split(": Revisions: ")[1].Split(". No revision is active yet")[0];
        Assert.True(Path.IsPathRooted(shown) && !shown.Contains("..", StringComparison.Ordinal), shown);
        Assert.EndsWith("/" + Path.GetFileName(Data), shown, StringComparison.Ordinal);
    }

    private static async Task ServesAsync(HostProcess host, int revision, string layer, string other)
    {
        var map = await GetAsync(host.Client, Map(layer));
        Assert.Equal((200, $"{revision}"), (map.Status, map.Revision));
        var capabilities = await GetAsync(host.Client, AccessHost.WmsCapabilities);
        Assert.Equal($"{revision}", capabilities.Revision);
        Assert.DoesNotContain(other, capabilities.Text, StringComparison.Ordinal);
        Assert.Contains($"revision {revision}.", (await GetAsync(host.Client, "/")).Text, StringComparison.Ordinal);
    }

    /// <summary>The first revision stays good in every case, and nobody asked for it.</summary>
    [Theory]
    [InlineData("active holds no number")]
    [InlineData("active is lost")]
    [InlineData("the active revision is lost")]
    [InlineData("one byte is changed")]
    [InlineData("a later format of the files")]
    [InlineData("a later version of the document")]
    [InlineData("unknown keys")]
    [InlineData("closed to this user")]
    public async Task An_active_revision_that_cannot_be_read_is_told_and_no_other_is_chosen(string what)
    {
        StoreTwo();
        var (active, text) = (2, "");
        switch (what)
        {
            case "active holds no number":
                _folder.Write("active", "x");
                break;
            case "active is lost":
                File.Delete(_folder.File("active"));
                break;
            case "the active revision is lost":
                _folder.Write("active", "3\n");
                active = 3;
                break;
            case "one byte is changed":
                _folder.Write(RevisionFolder.Yaml(2), Document("second_layer").Replace("second", "sekond"));
                break;
            case "a later format of the files":
                var facts = File.ReadAllText(_folder.File(RevisionFolder.Json(2)));
                _folder.Write(RevisionFolder.Json(2), facts.Replace("\"format\": 1", "\"format\": 2"));
                break;
            case "a later version of the document":
                _folder.WriteRevision(2, 1, text = Document("second_layer").Replace("version: 1", "version: 2"));
                break;
            case "unknown keys":
                _folder.WriteRevision(2, 1, text = "version: 1\nserver: { titel: x, colour: y }\n");
                break;
        }
        var before = _folder.Content();
        if (what == "closed to this user")
        {
            Assert.False(Environment.IsPrivilegedProcess, "Run this test as a normal user: root may read everything.");
            _folder.SetReadable(RevisionFolder.Yaml(2), false);
        }
        string[] errors = text == "" ? [] : [.. ConfigurationDocument.Parse(text).Errors.Select(Line)];
        var reason =
            what.StartsWith("active", StringComparison.Ordinal) ? Damaged
            : what == "closed to this user"
                ? "This user may not read the files of the directory. They must belong to the user that runs the server."
            : errors.Length > 0
                ? $"Revision 2 has {errors.Length} {(errors.Length == 1 ? "error" : "errors")}, listed above."
            : _folder.Open().Read(active).Error!.Message;

        await using var host = await HostProcess.StartWithAsync(Arguments, untilReady: false);

        await IsUnreadableAsync(host);
        Assert.Equal(Held(Data), Refused(Arguments));
        await host.StopAsync();
        Assert.Equal(0, host.ExitCode);
        string[] expected =
        [
            .. errors,
            $"Revisions: {Data}. The active revision cannot be read: {reason} The server serves no layers and is not ready. It "
                + "does not choose another revision by itself. Restore the files from a backup, then restart the server.",
        ];
        Assert.Equal(expected, Logged(host.Output, "error"));
        Assert.DoesNotContain("Configuration loaded", host.Output, StringComparison.Ordinal);
        _folder.SetReadable(RevisionFolder.Yaml(2), true);
        Assert.Equal(before, _folder.Content()); // nothing was repaired

        static string Line(ConfigurationError error) => $"revision 2:{error.Line}:{error.Column}: {error.Message}";
    }

    private async Task IsUnreadableAsync(HostProcess host)
    {
        Assert.Equal((200, """{"status":"live"}""", "none"), await GetAsync(host.Client, "/health/live"));
        Assert.Equal((503, """{"status":"unreadable"}""", "none"), await GetAsync(host.Client, "/health/ready"));
        var page = await GetAsync(host.Client, "/");
        Assert.Contains("state: <strong>unreadable</strong>", page.Text, StringComparison.Ordinal);
        Assert.Contains(Page, page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("is starting", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("revisions/", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(Data, page.Text, StringComparison.Ordinal);
        string[] requests =
        [
            Map("second_layer"),
            Map("first_layer"),
            AccessHost.WmsCapabilities,
            AccessHost.WfsCapabilities,
        ];
        foreach (var request in requests)
        {
            var answer = await GetAsync(host.Client, request);
            Assert.Equal((503, "none"), (answer.Status, answer.Revision));
            Assert.DoesNotContain("<Layer", answer.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_file_of_keys_changes_nothing_about_that()
    {
        StoreTwo();
        _folder.Write("active", "0\n");
        _folder.Write("documents/keys", KeyRig.Format);
        var variables = new Dictionary<string, string> { [KeyFile.Variable] = _folder.File("documents/keys") };

        await using var host = await HostProcess.StartWithAsync(Arguments, variables, untilReady: false);

        await IsUnreadableAsync(host);
    }

    /// <summary>It is a warning: the server neither refuses such a folder nor changes it.</summary>
    [Theory]
    [InlineData("777", "700", "")]
    [InlineData("702", "777", "|/revisions")]
    [InlineData("700", "703", "/revisions")]
    [InlineData("775", "770", null)]
    public async Task A_folder_that_everybody_can_change_is_told_once(string root, string revisions, string? told)
    {
        _folder.ApplyMany("one");
        var (outer, inner) = (Mode(root), Mode(revisions));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_folder.File("revisions"), inner);
            File.SetUnixFileMode(Data, outer);
        }

        await using var host = await HostProcess.StartWithAsync(Arguments);

        await host.StopAsync();
        Assert.Equal(
            told?.Split('|')
                .Select(f =>
                    $"Revisions: {Data}{f} can be changed by every user of this machine, so anyone could replace a revision. "
                    + "Allow only the user of the server, for example with chmod 700."
                )
                ?? [],
            Logged(host.Output, "warn")
        );
        Assert.Equal((outer, inner), (_folder.Mode(""), _folder.Mode("revisions")));

        static UnixFileMode Mode(string octal) => (UnixFileMode)Convert.ToInt32(octal, 8);
    }
}
