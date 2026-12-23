using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The program is killed at random moments, and right after an answer, while a client changes its configuration without a
/// pause, and sometimes again while it starts. Afterwards the last confirmed revision is active, or the one that was on its
/// way, and the map is that of the active revision. To repeat a run, set MAPVOLT_KILL_SEED to the seed that it printed. The
/// moments are parts of a time that each run measures, so what they hit may differ. A kill leaves what the program gave to
/// the system, so this says nothing about a power cut. <c>RevisionKillTests</c> has the moments inside the store.
/// </summary>
public sealed class ApplyKillTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const int Kills = 70;
    private const int FewestOpen = 21;
    private const long RunLock = 7_203_114_047;
    private const string Red = "#c01010";
    private const string Blue = "#1040c0";

    private readonly string _data = Directory.CreateTempSubdirectory("mapvolt-kill-").FullName;
    private readonly Dictionary<string, byte[]> _maps = [];

    /// <summary>Every revision that was active, in this order, with its colour.</summary>
    private readonly List<(long Number, string Colour)> _active = [];

    private NpgsqlConnection? _run;
    private HostProcess? _server;
    private int _starts;
    private TaskCompletionSource _answered = new();
    private int _unread;
    private volatile bool _isConnected;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        if (OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable(TestDatabase.Variable) is null or "")
        {
            return; // the test skips
        }
        _run = await SwitchDatabase.OpenAsync();
        await SwitchDatabase.RunAsync(
            _run,
            $"""
            SET lock_timeout = '10min';
            SELECT pg_advisory_lock({RunLock});
            DROP SCHEMA IF EXISTS apply_kill_tests CASCADE;
            CREATE SCHEMA apply_kill_tests;
            CREATE TABLE apply_kill_tests.places (id integer PRIMARY KEY, geom geometry(Polygon, 3857));
            INSERT INTO apply_kill_tests.places SELECT 1, ST_MakeEnvelope(0, 0, 1000, 1000, 3857);
            """
        );
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }
        Directory.Delete(_data, recursive: true);
        if (_run is not null)
        {
            await SwitchDatabase.RunAsync(_run, "DROP SCHEMA apply_kill_tests CASCADE");
            await _run.DisposeAsync(); // no pool: this ends the session and its lock
        }
    }

    [Fact]
    public async Task After_a_kill_the_last_confirmed_revision_is_active_or_the_one_on_its_way()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no signals.");
        _ = TestDatabase.ConnectionString(); // skips without a database
        var seed = int.TryParse(
            Environment.GetEnvironmentVariable("MAPVOLT_KILL_SEED"),
            CultureInfo.InvariantCulture,
            out var given
        )
            ? given
            : Random.Shared.Next();
        output.WriteLine($"seed {seed}");
        var random = new Random(seed);
        var clock = Stopwatch.StartNew();
        var (start, change) = await MeasuredAsync();
        output.WriteLine($"A start takes {start.TotalMilliseconds:F0} ms, a change {change.TotalMilliseconds:F0} ms.");
        var (open, arrived) = (0, 0);

        for (var kill = 1; kill <= Kills; kill++)
        {
            var moment = change * random.NextDouble();
            var isAnswered = kill % 10 == 2;
            var when = isAnswered ? "right after an answer" : $"after {moment.TotalMilliseconds:F1} ms";
            var context = $"kill {kill} {when}, seed {seed}";
            (_answered, _unread) = (new(), 3);
            var client = ChangeUntilKilledAsync(isRollback: kill % 3 == 0, context);
            // Sometimes at once after an answer, which must be true by then: few random moments are so close to one. Not after
            // the first one, which comes late because the server has just started.
            await (isAnswered ? Task.WhenAny(_answered.Task, client) : Task.Delay(moment, Ct));
            await _server!.KillAsync();

            var coming = await client.WaitAsync(TimeSpan.FromSeconds(30), Ct);

            if (kill % 10 == 5)
            {
                await HostProcess.KilledAsync(Arguments, Connection, start * random.NextDouble());
            }
            await StartAsync();
            open += coming is null ? 0 : 1;
            arrived += await CheckAsync(coming, context) ? 1 : 0;
            if (kill % 10 == 0)
            {
                await _server.KillAsync();
                await StartAsync();
                await CheckAsync(null, $"{context}, second start");
            }
        }

        output.WriteLine(
            $"{Kills} kills and {_starts} starts in {clock.Elapsed.TotalSeconds:F1} s: {open} kills hit an open request, and "
                + $"{arrived} of these revisions were active afterwards. {_active.Count} revisions were active."
        );
        Assert.True(open >= FewestOpen, $"Only {open} of {Kills} kills hit an open request, seed {seed}.");
    }

    /// <summary>What a request asks for. A rollback has the number of the content.</summary>
    private sealed record Change(string Colour, long? ContentOf);

    private string[] Arguments => ["--data-dir", _data];

    private static Dictionary<string, string> Connection =>
        new() { ["KILL_TESTS_DB"] = TestDatabase.ConnectionString() };

    private static string Document(string colour) => $$"""
        version: 1
        sources: { city: { type: postgis, connection: "env:KILL_TESTS_DB" } }
        layers:
          places:
            source: city
            table: apply_kill_tests.places
            styles: { default: { rules: [ { fill: "{{colour}}" } ] } }
        """;

    private async Task StartAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
            _server = null;
        }
        _starts++;
        _server = await HostProcess.StartWithAsync(Arguments, Connection);
    }

    /// <summary>The first three changes, each right after a start, as in the rounds. Both colours are stored then.</summary>
    private async Task<(TimeSpan Start, TimeSpan Change)> MeasuredAsync()
    {
        var (start, change) = (TimeSpan.Zero, TimeSpan.Zero);
        foreach (var next in new Change[] { new(Red, null), new(Blue, null), new(Red, 1) })
        {
            var clock = Stopwatch.StartNew();
            await StartAsync();
            start = clock.Elapsed > start ? clock.Elapsed : start;
            using var socket = Socket();
            clock.Restart();
            await ConfirmAsync(socket, next, "before the first kill");
            change = clock.Elapsed > change ? clock.Elapsed : change;
            _maps.TryAdd(next.Colour, await _server!.Client.GetByteArrayAsync(SwitchHost.Map, Ct));
            await CheckAsync(null, "before the first kill");
        }
        Assert.NotEqual(_maps[Red], _maps[Blue]);
        return (start, change);
    }

    /// <summary>Red and blue in turn. Returns the change that was open when the kill came, or null.</summary>
    private async Task<Change?> ChangeUntilKilledAsync(bool isRollback, string context)
    {
        using var socket = Socket();
        while (true)
        {
            var colour = _active[^1].Colour == Red ? Blue : Red;
            var next = new Change(colour, isRollback ? _active.Last(a => a.Colour == colour).Number : null);
            _isConnected = false;
            try
            {
                await ConfirmAsync(socket, next, context);
            }
            catch (HttpRequestException)
            {
                // Without a connection the server was dead before the request. The error of a request does not tell it: a
                // connection that ends early can have the same HttpRequestError as one that was refused.
                return _isConnected ? next : null;
            }
            catch (SocketException)
            {
                return null; // macOS: the server went away between the connection and the request
            }
        }
    }

    /// <summary>Sends the change. An answer must say that it is active, and from then on no kill may undo it.</summary>
    private async Task ConfirmAsync(HttpClient socket, Change change, string context)
    {
        long? before = _active.Count == 0 ? null : _active[^1].Number;
        var path = change.ContentOf is { } number ? $"/v1/rollback?to={number}" : $"/v1/apply?base={before}";
        using var content = change.ContentOf is null ? new StringContent(Document(change.Colour)) : null;
        using var answer = await socket.PostAsync(before is null ? "/v1/apply" : path, content, Ct);
        var text = await answer.Content.ReadAsStringAsync(Ct);
        using var json = JsonDocument.Parse(text);
        Assert.True(json.RootElement.GetProperty("outcome").GetString() == "active", $"{context}: {text}");
        Assert.Equal(before, json.RootElement.GetProperty("replaced").Deserialize<long?>());
        _active.Add((json.RootElement.GetProperty("revision").GetInt64(), change.Colour));
        if (--_unread == 0)
        {
            _answered.TrySetResult();
        }
    }

    /// <summary>
    /// What the server says after its start, against what the client knows. Returns whether the open change is active.
    /// </summary>
    private async Task<bool> CheckAsync(Change? coming, string context)
    {
        using var socket = Socket();
        using var status = JsonDocument.Parse(await socket.GetStringAsync("/v1/status", Ct));
        Assert.True(status.RootElement.GetProperty("state").GetString() == "ready", $"{context}: {status.RootElement}");
        var served = status.RootElement.GetProperty("revision").GetInt64();
        var confirmed = _active[^1].Number;
        var hasArrived = served != confirmed;
        if (hasArrived)
        {
            Assert.True(
                coming is not null && served > confirmed,
                $"{context}: {served} is active, {confirmed} was confirmed and {coming?.ToString() ?? "nothing"} was open."
            );
            Assert.Equal(coming!.ContentOf, status.RootElement.GetProperty("content_of").Deserialize<long?>());
            _active.Add((served, coming.Colour));
        }
        var map = await _server!.Client.GetByteArrayAsync(SwitchHost.Map, Ct);
        Assert.True(
            map.AsSpan().SequenceEqual(_maps[_active[^1].Colour]),
            $"{context}: the map is not that of {served}."
        );

        using var history = JsonDocument.Parse(await socket.GetStringAsync("/v1/revisions", Ct));
        var all = history.RootElement.GetProperty("revisions").EnumerateArray().ToList();
        Assert.All(all, r =>
            Assert.True(r.GetProperty("state").GetString() is not ("damaged" or "unknown"), $"{context}: {r}")
        );
        Assert.Equal(served, Numbers("active").Single());
        Assert.Equal(_active.SkipLast(1).Select(a => a.Number), Numbers("was active").Order());
        return hasArrived;

        IEnumerable<long> Numbers(string state) =>
            all.Where(r => r.GetProperty("state").GetString() == state).Select(r => r.GetProperty("number").GetInt64());
    }

    /// <summary>Each request has its own connection, as each command has.</summary>
    private HttpClient Socket() =>
        new(
            new SocketsHttpHandler
            {
                UseProxy = false,
                PooledConnectionLifetime = TimeSpan.Zero,
                ConnectCallback = async (_, ct) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path.Combine(_data, "admin", "socket")), ct);
                    _isConnected = true;
                    return new NetworkStream(socket, ownsSocket: true);
                },
            }
        )
        {
            BaseAddress = new Uri("http://mapvolt"),
            Timeout = TimeSpan.FromSeconds(20),
        };
}
