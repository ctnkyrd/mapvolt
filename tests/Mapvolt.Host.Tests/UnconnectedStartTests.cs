using Mapvolt.Config.Tests;
using Mapvolt.Testing;
using static Mapvolt.Host.Tests.StartTexts;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A stored revision whose connections have no value where the server starts now. The server serves what it can. A document
/// of <c>--config</c> is refused in the same case, because the person who wrote it is still there.
/// </summary>
[Trait("Package", "Start")]
public sealed class UnconnectedStartTests : IClassFixture<WfsDatabase>, IDisposable
{
    private const string Text = $$"""
        version: 1
        sources:
          city: { type: postgis, connection: "env:START_TESTS_CITY" }
          town: { type: postgis, connection: "env:START_TESTS_TOWN" }
        layers:
          lakes: { source: city, table: {{WfsDatabase.Schema}}.places }
          places: { source: town, table: {{WfsDatabase.Schema}}.places }
          roads: { source: city, table: {{WfsDatabase.Schema}}.places }
        """;
    private const string Format =
        " Write it as Host=...;Port=5432;Database=...;Username=...;Password=... A text that starts with postgresql:// is not "
        + "supported.";
    private const string Restart =
        " After the change, restart the server, unless it is the file of a new source: plan and apply read that one again.";
    private const string Degraded = """{"status":"degraded","sources":["city"],"unavailable_layers":2}""";

    private readonly RevisionFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static string Map(string layer) =>
        "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&STYLES=&CRS=EPSG:3857&BBOX=2900000,4000000,5100000,5300000&WIDTH=64"
        + $"&HEIGHT=64&FORMAT=image/png&LAYERS={layer}";

    private string[] Active(string text)
    {
        _folder.WriteRevision(1, null, RevisionFolder.Text("one"));
        _folder.WriteRevision(2, 1, text);
        _folder.Write("active", "2\n");
        return ["--data-dir", _folder.Path];
    }

    [Theory]
    [InlineData(null, "has no value in the environment of the server")]
    [InlineData(" ", "has no value in the environment of the server")]
    [InlineData("Host=db.hidden.example;Password=hunter2;Bogus", "cannot be read")]
    public async Task A_source_without_a_connection_is_down_and_the_others_are_served(string? city, string what)
    {
        var args = Active(Text);
        var variables = new Dictionary<string, string> { ["START_TESTS_TOWN"] = TestDatabase.ConnectionString() };
        if (city is not null)
        {
            variables["START_TESTS_CITY"] = city;
        }
        await using (var host = await HostProcess.StartWithAsync(args, variables))
        {
            var ready = await GetAsync(host.Client, "/health/ready");
            Assert.Equal((200, Degraded), (ready.Status, ready.Text));
            var off = await GetAsync(host.Client, Map("lakes"));
            Assert.Equal(503, off.Status);
            Assert.Contains(
                "Its table in source city cannot be read at the moment.",
                off.Text,
                StringComparison.Ordinal
            );
            var drawn = await GetAsync(host.Client, Map("places"));
            Assert.Equal((200, "2"), (drawn.Status, drawn.Revision));
            var page = (await GetAsync(host.Client, "/")).Text;

            await host.StopAsync();
            Assert.Equal(0, host.ExitCode);
            // The log hides every value of a connection, and a part of this text can be the name of a user.
            var said = new Secrets(variables.Values).Clean(
                $"sources.city: 2 layers are unavailable. Source city: the connection env:START_TESTS_CITY {what}.{Format}{Restart}"
            );
            var line = Assert.Single(Logged(host.Output, "warn"), l =>
                l.StartsWith("Configuration: revision", StringComparison.Ordinal)
            );
            Assert.Matches("^Configuration: revision 2:3:[0-9]+: ", line);
            Assert.EndsWith(said, line, StringComparison.Ordinal);
            Assert.DoesNotMatch("hunter2|hidden", host.Output + ready.Text + off.Text + page);
        }

        variables["START_TESTS_CITY"] = TestDatabase.ConnectionString();
        await using var again = await HostProcess.StartWithAsync(args, variables);
        Assert.Equal(200, (await GetAsync(again.Client, Map("lakes"))).Status);
    }

    [Fact]
    public async Task Without_any_connection_the_start_page_still_lists_every_layer()
    {
        var args = Active(
            Text.Replace("env:START_TESTS_TOWN", "file:/nonexistent-mapvolt/town", StringComparison.Ordinal)
        );

        await using var host = await HostProcess.StartWithAsync(args);

        Assert.Equal(
            (200, """{"status":"degraded","sources":["city","town"],"unavailable_layers":3}""", "none"),
            await GetAsync(host.Client, "/health/ready")
        );
        var page = (await GetAsync(host.Client, "/")).Text;
        Assert.Contains("<p>3 layers, revision 2.</p>", page, StringComparison.Ordinal);
        foreach (var layer in new[] { "lakes", "places", "roads" })
        {
            Assert.Contains($"<code>{layer}</code> (cannot be drawn now)", page, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_same_document_of_the_command_line_is_refused()
    {
        _folder.Write("documents/m.yaml", Text);
        var file = _folder.File("documents/m.yaml");

        var error = await HostProcess.RefusedAsync(["--config", file, "--data-dir", _folder.File("data")]);

        Assert.Equal(
            $"{file}: Source city: the connection env:START_TESTS_CITY has no value in the environment of the server.{Format}\n"
                + $"{file}: Source town: the connection env:START_TESTS_TOWN has no value in the environment of the server.{Format}\n",
            error
        );
    }

    [Fact]
    public async Task A_revision_without_layers_says_its_number()
    {
        await using var host = await HostProcess.StartWithAsync(Active(RevisionFolder.Text("two")));

        var page = (await GetAsync(host.Client, "/")).Text;

        Assert.Contains("<p>Revision 2 has no layers.</p>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("No layers yet", page, StringComparison.Ordinal);
        Assert.DoesNotContain("no configuration document", page, StringComparison.Ordinal);
        Assert.Equal((200, """{"status":"ready"}""", "none"), await GetAsync(host.Client, "/health/ready"));
    }
}
