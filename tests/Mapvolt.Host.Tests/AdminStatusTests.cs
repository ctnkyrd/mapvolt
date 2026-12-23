using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.RegularExpressions;
using Mapvolt.Config.Tests;
using Mapvolt.Engine;
using Mapvolt.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Mapvolt.Host.Tests;

/// <summary>
/// <c>status</c> answers in every state of the server, from memory alone. The answer is also asked for without the
/// program, because the program could leave out what the server should not have sent.
/// </summary>
[Trait("Package", "Admin")]
public sealed class AdminStatusTests : IClassFixture<WfsDatabase>, IDisposable
{
    private readonly AdminRig _rig = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _rig.Dispose();

    private const string Document = $$"""
        version: 1
        sources:
          city: { type: postgis, connection: "env:ADMIN_TESTS_CITY" }
          archive: { type: postgis, connection: "env:ADMIN_TESTS_ARCHIVE" }
        clients: { planning: {} }
        layers:
          parcels: { source: city, table: {{WfsDatabase.Schema}}.places, access: { public: map, planning: all } }
          roads: { source: city, table: {{WfsDatabase.Schema}}.places, access: { public: all } }
          wells: { source: archive, table: t.wells, access: { planning: all } }
        """;

    /// <summary>
    /// The database that is away has the name of its source. The name of the source stays readable; in a sentence that may
    /// come from the driver it is hidden, as in the log.
    /// </summary>
    [Fact]
    public async Task The_state_is_told_for_each_source_and_each_layer_and_no_value_of_a_connection()
    {
        _rig.Folder.WriteRevision(40, null, Document);
        _rig.Folder.WriteRevision(43, 40, Document);
        var facts = File.ReadAllText(_rig.Folder.File(RevisionFolder.Json(43)));
        _rig.Folder.Write(RevisionFolder.Json(43), facts.Replace("\"content_of\": null", "\"content_of\": 40"));
        _rig.Folder.Write("active", "43\n");
        await using var host = await _rig.ServeAsync(
            new Dictionary<string, string>
            {
                ["ADMIN_TESTS_CITY"] = TestDatabase.ConnectionString(),
                ["ADMIN_TESTS_ARCHIVE"] =
                    "Host=127.0.0.1;Port=1;Database=archive;Username=hidden_user;Password=hunter2",
            }
        );

        var text = await _rig.AnswerAsync("status");

        var time = Regex.Match(text, "since ([0-9]{2}:[0-9]{2}:[0-9]{2}) UTC").Groups[1].Value;
        Assert.InRange((DateTime.UtcNow - DateTime.UtcNow.Date - TimeSpan.Parse(time)).TotalMinutes, -1440, 2);
        Assert.Equal(
            $"""
            Revision 43 is active (stored 2026-12-13 14:02:11 UTC), with the content of revision 40.
            Server: degraded

            Sources:
              city     answers
              archive  does not answer since {time} UTC. It is asked again every 5 s.

            Layers: 3, 1 cannot be drawn
              Layer    Public  State
              parcels  maps    ok
              roads    all     ok
              wells    no      cannot be drawn: Source *** cannot be read at the moment.

            """,
            text
        );
        using var http = _rig.Http();
        foreach (var path in new[] { "/v1/status", "/v1/revisions" })
        {
            var json = await http.GetStringAsync(path, Ct);
            Assert.DoesNotMatch("hidden_user|hunter2|Port=|ayse", json);
            Assert.Equal(path == "/v1/status", json.Contains("env:ADMIN_TESTS_ARCHIVE", StringComparison.Ordinal));
        }
    }

    /// <summary>The socket is open before the first look at a database, which here takes the connection and says nothing.</summary>
    [Fact]
    public async Task A_server_that_is_starting_says_so()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var port = ((IPEndPoint)silent.LocalEndpoint).Port;
        _rig.Folder.WriteRevision(1, null, Document);
        _rig.Folder.Write("active", "1\n");
        var away = $"Host=127.0.0.1;Port={port};Database=d;Username=u;Password=p";
        await using var host = await _rig.ServeAsync(
            new Dictionary<string, string> { ["ADMIN_TESTS_CITY"] = away, ["ADMIN_TESTS_ARCHIVE"] = away },
            untilReady: false
        );

        Assert.Equal(
            "The server is still starting. Run mapvolt status again in a moment.\n",
            await _rig.AnswerAsync("status")
        );
        Assert.Equal(Document, await _rig.AnswerAsync("show"));
    }

    [Fact]
    public async Task Without_an_active_revision_it_says_what_to_do()
    {
        await using var host = await _rig.ServeAsync();

        Assert.Equal(
            "No revision is active yet, so the server has no layers. Apply a document: mapvolt apply mapvolt.yaml\n",
            await _rig.AnswerAsync("status")
        );
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("pointer")]
    [InlineData("folder")]
    public async Task A_revision_that_cannot_be_read_is_told_with_the_way_out(string what)
    {
        _rig.Folder.ApplyMany("one", "two");
        var text = "";
        switch (what)
        {
            case "changed":
                _rig.Folder.Write(RevisionFolder.Yaml(2), RevisionFolder.Text("tow"));
                text =
                    $"The active revision 2 cannot be read: {_rig.Folder.Open().Read(2).Error!.Message} The server serves no "
                    + "layers and does not choose another revision. Go back with mapvolt rollback N (mapvolt history lists "
                    + "them), or restore the files from a backup and restart the server.\n";
                break;
            case "pointer":
                _rig.Folder.Write("active", "x");
                text =
                    "The file 'active' is damaged. Choose the revision that should be live: mapvolt history, then mapvolt "
                    + "rollback N.\n";
                break;
            case "folder":
                File.Delete(_rig.Folder.File("active"));
                Directory.CreateDirectory(_rig.Folder.File("active"));
                text =
                    "'active' in the data directory is a folder. Remove it, then choose the live revision: mapvolt history, "
                    + "then mapvolt rollback N.\n";
                break;
        }

        await using var host = await _rig.ServeAsync(untilReady: false);

        Assert.Equal(text, await _rig.AnswerAsync("status"));
    }

    /// <summary>A server that is drawing with all its might is the one that somebody asks about.</summary>
    [Fact]
    public async Task It_waits_for_no_CPU_slot()
    {
        _rig.Folder.ApplyMany("one");
        await using var host = await RunningHost.StartAsync(data: _rig.Data);
        var slots = host.Services.GetRequiredService<CpuSlots>();
        var rent = typeof(CpuSlots).GetMethod("RentAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (var i = 0; i < slots.Count; i++)
        {
            rent.Invoke(slots, [TimeSpan.FromSeconds(5), false, Ct, null]); // they are free, so it does not wait
        }
        Assert.Equal(slots.Count, slots.InUse);

        Assert.StartsWith("Revision 1 is active", await _rig.AnswerAsync("status"), StringComparison.Ordinal);
    }
}
