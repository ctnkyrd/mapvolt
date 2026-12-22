using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mapvolt.Config.Tests;
using Mapvolt.Engine;
using Mapvolt.Sources.PostGis.Tests;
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
              wells    no      cannot be drawn: Its table in source *** cannot be read at the moment.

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

    /// <summary>The line has the sentence of the log, and it goes when the file is in order.</summary>
    [Fact]
    public async Task A_problem_with_the_file_of_keys_has_a_line()
    {
        _rig.Folder.ApplyMany("one");
        var keys = _rig.Folder.File("keys");
        await using var host = await _rig.ServeAsync(new Dictionary<string, string> { [KeyFile.Variable] = keys });
        var problem = $"The file {keys} named by MAPVOLT_KEYS does not exist. No key is valid.";
        Assert.Contains($"keys: {problem}", StartTexts.Logged(host.Output, "warn"));

        var text = await _rig.AnswerAsync("status");

        Assert.Equal(["Server: degraded", $"Keys: {problem}", ""], text.Split('\n')[1..4]);
        _rig.Folder.Write("keys", KeyRig.Format);
        for (var watch = Stopwatch.StartNew(); text.Contains("Keys", StringComparison.Ordinal); )
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), text);
            text = await _rig.AnswerAsync("status");
        }
        Assert.Equal(["Server: ready", ""], text.Split('\n')[1..3]);
    }

    /// <summary>
    /// A map got no answer, and the server asks the database itself, for at most 7 s here. Until that is over nobody knows
    /// whether the source works.
    /// </summary>
    [Fact]
    public async Task A_source_in_doubt_is_neither_called_working_nor_away()
    {
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        _rig.Folder.WriteRevision(
            1,
            null,
            $$"""
            version: 1
            limits: { deadline: 2s }
            sources: { city: { type: postgis, connection: "env:ADMIN_TESTS_CITY" } }
            layers: { parcels: { source: city, table: {{WfsDatabase.Schema}}.places } }
            """
        );
        _rig.Folder.Write("active", "1\n");
        await using var host = await _rig.ServeAsync(
            new Dictionary<string, string> { ["ADMIN_TESTS_CITY"] = proxy.ConnectionString }
        );
        Assert.Contains("\n  city  answers\n", await _rig.AnswerAsync("status"), StringComparison.Ordinal);

        proxy.Freeze();
        var map = await StartTexts.GetAsync(
            host.Client,
            "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=parcels&STYLES=&CRS=EPSG:3857"
                + "&BBOX=2900000,4000000,5100000,5300000&WIDTH=64&HEIGHT=64&FORMAT=image/png"
        );

        Assert.Equal(503, map.Status);
        Assert.Contains(
            "\n  city  did not answer a request. The server is asking it now.\n",
            await _rig.AnswerAsync("status"),
            StringComparison.Ordinal
        );
    }

    /// <summary>
    /// A database that refuses a statement or a connection does answer, so nobody should look for it in the network. Here a
    /// row breaks the view of one layer, and the database of the other source does not exist.
    /// </summary>
    [Fact]
    public async Task A_source_that_answers_with_errors_is_not_called_silent()
    {
        const string Notes = WfsDatabase.Schema + ".status_notes";
        const string View = WfsDatabase.Schema + ".status_readings";
        await WfsDatabase.RunAsync(
            $"""
            CREATE TABLE {Notes} (id integer PRIMARY KEY, note text, geom geometry(Point, 3857));
            INSERT INTO {Notes} VALUES (1, '1', 'SRID=3857;POINT(5 5)');
            CREATE VIEW {View} AS SELECT id, geom FROM {Notes} WHERE note::integer > 0;
            """
        );
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        _rig.Folder.WriteRevision(
            1,
            null,
            $$"""
            version: 1
            limits: { deadline: 2s }
            sources:
              city: { type: postgis, connection: "env:ADMIN_TESTS_CITY" }
              lost: { type: postgis, connection: "env:ADMIN_TESTS_LOST" }
            layers:
              readings: { source: city, table: {{View}}, key: id }
              wells: { source: lost, table: t.wells }
            """
        );
        _rig.Folder.Write("active", "1\n");
        await using var host = await _rig.ServeAsync(
            new Dictionary<string, string>
            {
                ["ADMIN_TESTS_CITY"] = proxy.ConnectionString,
                ["ADMIN_TESTS_LOST"] = TestDatabase.ConnectionString() + ";Database=mapvolt_no_such_database",
            }
        );
        const string OnlyErrors = "has answered only with errors since [0-9]{2}:[0-9]{2}:[0-9]{2} UTC\\.";
        await SaysAsync("answers", OnlyErrors);

        await WfsDatabase.RunAsync($"UPDATE {Notes} SET note = 'no number'");
        Assert.Equal(503, await MapAsync());
        await SaysAsync(OnlyErrors, OnlyErrors);
        var first = await SourceAsync();
        Assert.Equal(503, await MapAsync());
        Assert.Equal(first, await SourceAsync()); // the time of the first error

        proxy.Freeze();
        Assert.Equal(503, await MapAsync());
        await SaysAsync("(did not answer a request|does not answer since) .*", OnlyErrors);

        await WfsDatabase.RunAsync($"UPDATE {Notes} SET note = '1'");
        proxy.Thaw();
        for (var watch = Stopwatch.StartNew(); await MapAsync() != 200; )
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), await _rig.AnswerAsync("status"));
        }
        await SaysAsync("answers", OnlyErrors);
        Assert.NotEqual(first.State, (await SourceAsync()).State);

        async Task<int> MapAsync() =>
            (
                await StartTexts.GetAsync(
                    host.Client,
                    "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=readings&STYLES=&CRS=EPSG:3857&BBOX=0,0,10,10"
                        + "&WIDTH=64&HEIGHT=64&FORMAT=image/png"
                )
            ).Status;

        async Task SaysAsync(string city, string lost) =>
            Assert.Matches($"\n  city  {city}\n  lost  {lost}\n", await _rig.AnswerAsync("status"));

        async Task<(string? State, string? Since)> SourceAsync()
        {
            using var http = _rig.Http();
            using var json = JsonDocument.Parse(await http.GetStringAsync("/v1/status", Ct));
            var source = json.RootElement.GetProperty("sources")[0];
            return (source.GetProperty("state").GetString(), source.GetProperty("since").GetString());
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
                    "The file 'active' is damaged or missing. Choose the revision that should be live: mapvolt history, then mapvolt "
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
