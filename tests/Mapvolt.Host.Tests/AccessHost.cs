using System.Collections.Frozen;
using System.Net.Sockets;
using System.Text;
using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Mapvolt.Projection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The host in this process, with a file of keys and with documents that name clients. No configuration document can
/// name clients yet, so the snapshots are built here and activated directly. The host keeps the file that
/// <c>MAPVOLT_KEYS</c> names in <see cref="ServerState.Keys"/>; the tests put their own file there, so that no variable
/// of this process changes. That is the one seam these tests assume: the access step finds keys through it.
/// </summary>
internal sealed class AccessHost : IAsyncDisposable
{
    public const string Planning = "planning";

    /// <summary>The one text of the host for a request that has no valid key.</summary>
    public const string NoValidKey =
        "The request has no valid access key. Send one key as the password of HTTP Basic or as a Bearer token, "
        + "in one Authorization header of at most 1,024 characters, never in the address.";

    /// <summary>The warning for a key of the file that came in the address, at most one a minute for each key id.</summary>
    public static string Exposed(TestKey key, string client, int count = 1) =>
        $"access: the key {key.Id} of client {client} was sent in the address of {count} request(s) since the last "
        + "line about it. Proxies and access logs on the way may now hold it: revoke it, and send keys only in the "
        + "Authorization header.";

    /// <summary>The error for a route that is neither open nor marked.</summary>
    public static string Unmarked(string method, string pattern) =>
        $"access: the route {method} {pattern} is neither open nor marked AsksRights, so it is answered with 500 "
        + "while clients exist.";

    public const string BasicChallenge = "Basic realm=\"Mapvolt\", charset=\"UTF-8\"";
    public const string BearerChallenge = "Bearer realm=\"Mapvolt\"";

    public const string WmsCapabilities = "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetCapabilities";
    public const string WfsCapabilities = "/wfs?SERVICE=WFS&REQUEST=GetCapabilities";

    /// <summary>Routes that read no key.</summary>
    public static readonly string[] OpenRoutes = ["/", "/health/live", "/health/ready"];

    private static readonly Crs Mercator = new ClosedFormProjection().Resolve("EPSG:3857");

    private readonly WebApplication _app;
    private readonly string _data;

    private AccessHost(WebApplication app, string data, KeyRig keys, Logs logs, TrippingClock? trip)
    {
        (_app, _data) = (app, data);
        Keys = keys;
        Logs = logs;
        Trip = trip;
        State = app.Services.GetRequiredService<ServerState>();
        Initial = State.Current ?? throw new InvalidOperationException("The host without a document has no snapshot.");
        Port = new Uri(app.Urls.Single()).Port;
        Client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(30) };
        var random = new Random(4721);
        PlanningKey = TestKey.Make(random);
        SurveyorsKey = TestKey.Make(random);
        RevokedKey = TestKey.Make(random);
        ExpiredKey = TestKey.Make(random);
        UnknownKey = TestKey.Make(random);
    }

    public HttpClient Client { get; }
    public int Port { get; }

    /// <summary>Every route of the host, also those that a test added.</summary>
    public IEnumerable<Endpoint> Endpoints => ((IEndpointRouteBuilder)_app).DataSources.SelectMany(s => s.Endpoints);
    public ServerState State { get; }
    public KeyRig Keys { get; }

    /// <summary>Every line that the host logged, before any filter of the console.</summary>
    public Logs Logs { get; }

    /// <summary>Set when the host was started with a clock that can run an action at the first lookup of a key.</summary>
    public TrippingClock? Trip { get; }

    /// <summary>The snapshot that the host activated by itself, for its settings.</summary>
    public Snapshot Initial { get; }

    public TestKey PlanningKey { get; }

    /// <summary>Valid, for a client that no snapshot here names.</summary>
    public TestKey SurveyorsKey { get; }
    public TestKey RevokedKey { get; }
    public TestKey ExpiredKey { get; }

    /// <summary>Of the form of a key, but in no line of the file.</summary>
    public TestKey UnknownKey { get; }

    /// <param name="routes">Adds routes before the start, as a module would.</param>
    /// <param name="withKeys">False: the host has no file of keys, as without <c>MAPVOLT_KEYS</c>.</param>
    /// <param name="tripping">Gives the file of keys a <see cref="TrippingClock"/>.</param>
    public static async Task<AccessHost> StartAsync(
        Action<WebApplication>? routes = null,
        bool withKeys = true,
        bool tripping = false
    )
    {
        TrippingClock? trip = null;
        var keys = new KeyRig(rig => new KeyFile(
            KeyRig.Path,
            rig.Files,
            tripping ? trip = new TrippingClock(rig.Clock) : rig.Clock,
            rig.Logs
        ));
        var data = Path.Combine(Path.GetTempPath(), $"mapvolt-access-{Guid.NewGuid().ToString("N")[..12]}"); // the server makes it
        var app = MapvoltHost.Build(["serve", "--listen", "127.0.0.1:0", "--data-dir", data]);
        var logs = new Logs();
        app.Services.GetRequiredService<ILoggerFactory>().AddProvider(new LogsProvider(logs));
        routes?.Invoke(app);
        if (withKeys)
        {
            app.Services.GetRequiredService<ServerState>().Keys = keys.File;
        }
        await app.StartAsync(TestContext.Current.CancellationToken);
        var host = new AccessHost(app, data, keys, logs, trip);
        keys.Applies(
            KeyRig.Content(
                host.PlanningKey.Line(),
                host.SurveyorsKey.Line("surveyors"),
                host.RevokedKey.Line(more: ",\"revoked\":\"2026-12-15\""),
                host.ExpiredKey.Line(more: ",\"expires\":\"2026-12-19\"")
            )
        );
        Assert.Equal(Planning, keys.File.ClientOf(host.PlanningKey.Key));
        return host;
    }

    /// <summary>Basic with the key as password. The user name is ignored by the server.</summary>
    public static string Basic(TestKey key, string user = "anyname") =>
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + key.Key));

    public static string Bearer(TestKey key) => "Bearer " + key.Key;

    /// <summary>No clients: every layer is public, as a document of today.</summary>
    public Snapshot Open() => World(11, [], Layer("roads", All()), Layer("parcels", All()));

    /// <summary>The client planning; roads are public, parcels are for planning alone.</summary>
    public Snapshot Restricted(ServerSettings? server = null) =>
        World(12, [Planning], Layer("roads", All()), Layer("parcels", All(Planning)), server);

    /// <summary>The client planning, and no layer is public.</summary>
    public Snapshot NothingPublic(ServerSettings? server = null) =>
        World(13, [Planning], Layer("roads", All(Planning)), Layer("parcels", All(Planning)), server);

    public void Activate(Snapshot snapshot)
    {
        State.Activate(snapshot);
        Assert.Same(snapshot, State.Current);
    }

    public Task<Answer> GetAsync(
        string target,
        string? authorization = null,
        bool head = false,
        HttpClient? client = null
    ) => SendAsync(head ? HttpMethod.Head : HttpMethod.Get, target, authorization, client);

    public async Task<Answer> SendAsync(
        HttpMethod method,
        string target,
        string? authorization = null,
        HttpClient? client = null
    )
    {
        using var request = new HttpRequestMessage(method, target);
        if (authorization is not null)
        {
            Assert.True(request.Headers.TryAddWithoutValidation("Authorization", authorization));
        }
        using var response = await (client ?? Client).SendAsync(request, TestContext.Current.CancellationToken);
        return await Answer.OfAsync(response);
    }

    /// <summary>Sends the head of a request as it is, on a connection of its own, and reads until the server closes.</summary>
    /// <param name="head">Request line and header lines, each ending with CR LF; the empty line is added here.</param>
    public async Task<Answer> SendRawAsync(string head)
    {
        var ct = TestContext.Current.CancellationToken;
        using var socket = new TcpClient();
        await socket.ConnectAsync("127.0.0.1", Port, ct);
        var stream = socket.GetStream();
        await stream.WriteAsync(Encoding.Latin1.GetBytes(head + "Connection: close\r\n\r\n"), ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        using var all = new MemoryStream();
        await stream.CopyToAsync(all, limit.Token);
        return Answer.Of(Encoding.Latin1.GetString(all.ToArray()));
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await _app.StopAsync(limit.Token);
        await _app.DisposeAsync();
        Keys.Dispose();
        Directory.Delete(_data, recursive: true);
    }

    private static (string Who, LayerRights What)[] All(string who = LayerDefinition.Public) =>
        [(who, LayerRights.All)];

    private Snapshot World(
        long revision,
        string[] clients,
        CompiledLayer roads,
        CompiledLayer parcels,
        ServerSettings? server = null
    ) =>
        new(
            revision,
            $"digest-{revision}",
            server ?? Initial.Server,
            [Mercator],
            [roads, parcels],
            new[] { roads, parcels }.ToFrozenDictionary(l => l.Definition.Name, StringComparer.Ordinal)
        )
        {
            Clients = clients.ToFrozenSet(StringComparer.Ordinal),
        };

    public static CompiledLayer Layer(string name, (string Who, LayerRights What)[] access)
    {
        var box = new Box(3_200_000, 4_800_000, 3_300_000, 5_050_000);
        return new CompiledLayer(
            new LayerDefinition(
                name,
                name,
                "",
                "city",
                "t." + name,
                null,
                null,
                [],
                null,
                null,
                LayerServices.Wms | LayerServices.Wfs,
                null,
                null,
                OverviewMode.Auto,
                null,
                access.ToFrozenDictionary(a => a.Who, a => a.What, StringComparer.Ordinal)
            ),
            new LayerFacts(Mercator, GeometryKind.Polygon, ["id"], true, 1, box, null, [], [], "geom"),
            "build",
            [],
            [
                new CompiledStyle(
                    "default",
                    1,
                    [new CompiledRule(-1, 0, double.PositiveInfinity, new(1, 2, 3, 255), null, null)]
                ),
            ],
            new LayerExtent(new Box(28.7, 39.5, 29.6, 41.2), [new PublishedBox(Mercator, box)])
        );
    }

    private sealed class LogsProvider(Logs logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => logs;

        public void Dispose() { }
    }
}

/// <summary>Status, the header values as they came, and the body of one answer.</summary>
internal sealed record Answer(int Status, ILookup<string, string> Headers, string Body)
{
    public string[] Values(string name) => [.. Headers[name]];

    /// <summary>The comma-separated tokens of all lines of a header, in lower case.</summary>
    public string[] Tokens(string name) =>
        [
            .. Values(name)
                .SelectMany(v => v.Split(','))
                .Select(t => t.Trim().ToLowerInvariant())
                .Where(t => t.Length > 0),
        ];

    public string Revision => Values("Mapvolt-Revision").SingleOrDefault() ?? "none";

    public override string ToString() =>
        $"{Status}, {string.Join("; ", Headers.Select(h => $"{h.Key}: {string.Join(" | ", h)}"))}\n{Body[..Math.Min(Body.Length, 400)]}";

    public static async Task<Answer> OfAsync(HttpResponseMessage response)
    {
        var lines = response
            .Headers.NonValidated.Concat(response.Content.Headers.NonValidated)
            .SelectMany(h => h.Value.Select(v => (h.Key, Value: v)));
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return new(
            (int)response.StatusCode,
            lines.ToLookup(l => l.Key, l => l.Value, StringComparer.OrdinalIgnoreCase),
            body
        );
    }

    public static Answer Of(string raw)
    {
        var end = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(end > 0, $"No complete answer came back: {raw}");
        var lines = raw[..end].Split("\r\n");
        var headers = lines[1..]
            .Select(l => (Name: l[..l.IndexOf(':', StringComparison.Ordinal)], Value: l[(l.IndexOf(':') + 1)..].Trim()))
            .ToLookup(h => h.Name, h => h.Value, StringComparer.OrdinalIgnoreCase);
        return new(
            int.Parse(lines[0].Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture),
            headers,
            raw[(end + 4)..]
        );
    }
}

/// <summary>A manual clock that runs one action at the first time it is read after <see cref="Arm"/>.</summary>
internal sealed class TrippingClock(ManualClock inner) : TimeProvider
{
    private Action? _armed;
    private int _fired;

    public bool Fired => Volatile.Read(ref _fired) == 1;

    public void Arm(Action action) => Volatile.Write(ref _armed, action);

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override long GetTimestamp()
    {
        Trip();
        return inner.GetTimestamp();
    }

    public override DateTimeOffset GetUtcNow()
    {
        Trip();
        return inner.GetUtcNow();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        inner.CreateTimer(callback, state, dueTime, period);

    private void Trip()
    {
        if (Interlocked.Exchange(ref _armed, null) is { } action)
        {
            action();
            Volatile.Write(ref _fired, 1);
        }
    }
}
