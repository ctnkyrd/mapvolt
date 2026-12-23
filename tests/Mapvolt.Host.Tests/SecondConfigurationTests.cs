using System.Net.Http.Headers;
using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tests;
using Mapvolt.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.SwitchHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A second configuration is built by the factory of the running server, in the two steps that <c>apply</c> needs, and
/// behaves as if the server had started with it. The class runs alone, because it names a file of keys for this process.
/// </summary>
[Collection(nameof(HostAlone))]
public sealed class SecondConfigurationTests : IClassFixture<SwitchDatabase>, IDisposable
{
    private static readonly TestKey _planning = TestKey.Make(new Random(9201));
    private static readonly TestKey _surveyors = TestKey.Make(new Random(9202));
    private readonly RevisionFolder _folder = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    /// <summary>A file with a connection. Null: the one of the test database.</summary>
    private string Connection(string name, string? text = null)
    {
        _folder.Write($"documents/{name}", text ?? TestDatabase.ConnectionString());
        return _folder.File($"documents/{name}");
    }

    /// <summary>With a client, a system that is not offered and no https address: more than one kind of warning.</summary>
    private static string Restricted(string connection) =>
        Document('b', connection)
            .Replace("title:", "crs: [EPSG:5254], title:", StringComparison.Ordinal)
            .Replace("layers:", "clients: { planning: {} }\nlayers:", StringComparison.Ordinal)
            .Replace("    source:", "    access: { planning: all }\n    source:", StringComparison.Ordinal);

    private sealed class Server(WebApplication app, CapturedLog log) : IAsyncDisposable
    {
        public HttpClient Client { get; } = new() { BaseAddress = new Uri(app.Urls.Single()) };
        public IServiceProvider Services => app.Services;
        public LiveConfigurations All => app.Services.GetRequiredService<LiveConfigurations>();
        public ConfigurationFactory Factory => app.Services.GetRequiredService<ConfigurationFactory>();

        /// <summary>Everything that was logged, before the filter of the console.</summary>
        public CapturedLog Log => log;

        /// <summary>The lines of the loops, with their levels.</summary>
        public string[] Lines =>
            [
                .. log
                    .Lines.Where(l => l.Category == typeof(SnapshotLoader).FullName)
                    .Select(l => $"{l.Level}: {l.Text}"),
            ];

        public Task LoadedAsync(int revision) =>
            LoopRig.UntilAsync(
                () =>
                    Lines.Any(l =>
                        l.Contains($", revision {revision}. The server is ready.", StringComparison.Ordinal)
                    ),
                $"revision {revision} is loaded"
            );

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.StopAsync(CancellationToken.None);
            await app.DisposeAsync();
        }
    }

    /// <summary>Starts with this document as the active revision, 1 or 2.</summary>
    private async Task<Server> StartAsync(int revision, string text, bool withKeys = false)
    {
        _folder.WriteRevision(1, null, text);
        _folder.WriteRevision(2, 1, text);
        _folder.Write("active", $"{revision}\n");
        _folder.Write("documents/keys", KeyRig.Content(_planning.Line(), _surveyors.Line("surveyors")));
        WebApplication app;
        Environment.SetEnvironmentVariable(KeyFile.Variable, withKeys ? _folder.File("documents/keys") : null);
        try
        {
            app = MapvoltHost.Build(["serve", "--listen", "127.0.0.1:0", "--data-dir", _folder.Path]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(KeyFile.Variable, null); // it was read at the start
        }
        var log = new CapturedLog();
        app.Services.GetRequiredService<ILoggerFactory>().AddProvider(log);
        await app.StartAsync(Ct);
        var server = new Server(app, log);
        await server.LoadedAsync(revision);
        return server;
    }

    [Fact]
    public async Task One_switch_writes_the_lines_of_a_start_with_the_same_document_and_not_before_it()
    {
        var text = Restricted(Connection("b"));
        string[] atStart;
        await using (var started = await StartAsync(2, text, withKeys: true))
        {
            atStart = started.Lines;
        }
        foreach (
            var part in new[] { "EPSG:5254", "No spatial index", "belong to clients", "public_url", "Public layers" }
        )
        {
            Assert.Single(atStart, l => l.Contains(part, StringComparison.Ordinal));
        }

        await using var server = await StartAsync(1, Document('a', Connection("a")), withKeys: true);
        var before = server.Lines;
        var next = await BuildAsync(server.Services, 2, text);
        await SilentRig.SettleAsync();
        Assert.Equal(before, server.Lines);
        server.All.Switch(next);
        await server.LoadedAsync(2);
        await SilentRig.SettleAsync();

        Assert.Equal(atStart, server.Lines[before.Length..]);
    }

    [Fact]
    public async Task The_keys_of_the_server_open_the_second_configuration()
    {
        await using var server = await StartAsync(1, Document('a', Connection("a")), withKeys: true);

        server.All.Switch(await BuildAsync(server.Services, 2, Restricted(Connection("b"))));

        Assert.Equal((401, "2"), await GetAsync(null));
        Assert.Equal((200, "2"), await GetAsync(_planning));

        async Task<(int, string)> GetAsync(TestKey? key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Map);
            request.Headers.Authorization = key is null ? null : new AuthenticationHeaderValue("Bearer", key.Key);
            using var answer = await server.Client.SendAsync(request, Ct);
            return ((int)answer.StatusCode, answer.Headers.GetValues("Mapvolt-Revision").Single());
        }
    }

    /// <summary>The layer keeps what is known of its table, so only the source can tell that nothing can be read.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("Host=127.0.0.1;Port=1;Username=nobody;Database=none")]
    public async Task A_source_that_is_silent_in_the_compile_is_down_from_the_switch_on(string connection)
    {
        var text = Document('a', Connection("a"));
        await using var server = await StartAsync(1, text);
        var first = server.All.Active;
        Connection("a", connection);
        var document = RevisionFolder.Document(text.Replace("Schema a", "Another title", StringComparison.Ordinal));

        var ready = server.Factory.Prepare(document); // a source without a value is no error here
        Assert.Empty(ready.State.DownSources);
        var result = await SnapshotCompiler.CompileAsync(
            document,
            0,
            ready.Sources,
            server.Services.GetRequiredService<IProjection>(),
            Ct,
            new RunningConfiguration(first.Document, first.State.Current!)
        );

        Assert.Equal(["city_a"], ready.State.DownSources);
        Assert.Empty(first.State.DownSources);
        var next = server.Factory.Complete(
            ready,
            new RevisionFacts(2, default, null, null, null, ""),
            new Compiled(result.Snapshot!, result.Unchecked, result.Warnings)
        );
        server.All.Switch(next);
        var health = await server.Client.GetStringAsync("/health/ready", Ct);
        // The loop asks at once too. When that has failed, the health also counts the layer.
        Assert.StartsWith("""{"status":"degraded","sources":["city_a"]""", health, StringComparison.Ordinal);
        using var map = await server.Client.GetAsync(Map, Ct);
        Assert.Equal((503, "2"), ((int)map.StatusCode, map.Headers.GetValues("Mapvolt-Revision").Single()));
    }

    /// <summary>A silent database ends a map only at the deadline, so with a short one a shorter silence is a doubt.</summary>
    [Fact]
    public async Task The_second_configuration_doubts_a_source_by_its_own_deadline()
    {
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        await using var server = await StartAsync(1, Document('a', Connection("a")));
        var next = await BuildAsync(
            server.Services,
            2,
            Document('b', Connection("b", proxy.ConnectionString), deadline: 2)
        );
        server.All.Switch(next);
        await server.LoadedAsync(2);
        Assert.True(next.State.Works("city_b"));

        proxy.Freeze();
        using var map = await server.Client.GetAsync(Map, Ct);

        Assert.Equal(503, (int)map.StatusCode);
        Assert.False(next.State.Works("city_b"), "The source was silent for a whole map, and nobody doubts it.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_the_compile_opens_connections_and_what_is_thrown_away_closes_them_all(bool isComplete)
    {
        using var a = new StallingProxy(TestDatabase.ConnectionString());
        using var b = new StallingProxy(TestDatabase.ConnectionString());
        await using var server = await StartAsync(1, Document('a', Connection("first")));
        var first = server.All.Active;
        var document = RevisionFolder.Document(
            $$"""
            version: 1
            sources:
              one: { type: postgis, connection: "file:{{Connection("one", a.ConnectionString)}}" }
              two: { type: postgis, connection: "file:{{Connection("two", b.ConnectionString)}}" }
            layers:
              places: { source: one, table: switch_tests_a.places }
              others: { source: two, table: switch_tests_b.places }
            """
        );

        // Without a compile no pool has a connection that a hidden question could use.
        var untouched = server.Factory.Complete(
            server.Factory.Prepare(document),
            new RevisionFacts(2, default, null, null, null, ""),
            new Compiled(first.State.Current!, [], [])
        );
        var ready = server.Factory.Prepare(document);
        await SilentRig.SettleAsync();
        Assert.Equal((0, 0), (a.Accepted, b.Accepted));
        await untouched.DisposeAsync();
        var projection = server.Services.GetRequiredService<IProjection>();
        var result = await SnapshotCompiler.CompileAsync(document, 0, ready.Sources, projection, Ct);
        var opened = (a.Accepted, b.Accepted);
        Assert.True(a.Live > 0 && b.Live > 0, "The compile did not read through both proxies.");
        IAsyncDisposable thrownAway = ready;
        if (isComplete)
        {
            var next = server.Factory.Complete(
                ready,
                new RevisionFacts(2, default, null, null, null, ""),
                new Compiled(result.Snapshot!, result.Unchecked, result.Warnings)
            );
            Assert.Same(ready.State, next.State);
            Assert.Equal(2, next.State.Current!.Revision); // it was compiled as number 0
            await SilentRig.SettleAsync();
            Assert.Equal(opened, (a.Accepted, b.Accepted));
            thrownAway = next;
        }
        await thrownAway.DisposeAsync();

        await LoopRig.UntilAsync(() => a.Live + b.Live == 0, "all connections are closed");
        Assert.Same(first, server.All.Active);
        Assert.Equal(200, (int)(await server.Client.GetAsync(Map, Ct)).StatusCode);
    }

    /// <summary>
    /// The file changes between any two reads, as when an operator writes it at the wrong moment. The text that is told
    /// is the one that the driver uses, and the log hides it. No assertion here prints a text: the output of a test is
    /// public.
    /// </summary>
    [Fact]
    public async Task The_text_of_each_connection_that_can_be_asked_is_the_one_in_use()
    {
        using var database = new UserListener();
        using var file = new ChangingFile(n => $"{database.Connection};Username=user-of-{n};Password=pw-of-{n}");
        await using var server = await StartAsync(1, Document('a', Connection("a")));
        var secrets = server.Services.GetRequiredService<Secrets>();
        var document = RevisionFolder.Document($"version: 1\nsources: {{ {file.Sources(20)} }}\n");
        var layer = server.All.Active.Document.Layers[0];
        var seen = new HashSet<string>();
        for (var end = DateTime.UtcNow.AddSeconds(30); seen.Count < ChangingFile.Enough; )
        {
            Assert.True(DateTime.UtcNow < end, "The file did not change while it was read.");
            await using var ready = server.Factory.Prepare(document);
            Assert.Equal(20, ready.Connections.Count);
            foreach (var (source, known) in ready.Connections)
            {
                await Assert.ThrowsAsync<MapvoltException>(async () =>
                    await ready.Sources.Get(source).InspectAsync(layer with { Source = source }, Ct)
                );
                var number = database.Last!["user-of-".Length..];
                Assert.True(
                    known == $"{database.Connection};Username=user-of-{number};Password=pw-of-{number}",
                    "Not the text that is used."
                );
                Assert.True(secrets.Clean(known) == "***", "The log would show the text.");
                Assert.True(secrets.Clean($"a pw-of-{number}") == "a ***", "The log would show the password.");
                seen.Add(number);
            }
        }
    }

    [Fact]
    public async Task The_text_of_each_connection_can_be_asked_and_nothing_shows_it()
    {
        const string Password = "pw-of-read-";
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        var original = $"{TestDatabase.ConnectionString()};SSL Password={Password}first";
        await using var server = await StartAsync(1, Document('a', Connection("a", original)));
        Assert.True(server.All.Active.Connections["city_a"] == original, "Not the text of the first configuration.");
        var second = $"{proxy.ConnectionString};SSL Password={Password}second";
        var text = Document('b', Connection("b", second))
            .Replace("sources: {", "sources: { none: { type: postgis, connection: \"env:NOT_SET_HERE\" },");

        var next = await BuildAsync(server.Services, 2, text);
        Assert.Equal(["city_b"], next.Connections.Keys); // the other one has no text
        Assert.True(next.Connections["city_b"] == second, "Not the text of the second configuration.");
        server.All.Switch(next);
        await server.LoadedAsync(2);
        proxy.Dispose();
        using var failed = await server.Client.GetAsync(Map, Ct); // the driver has something to say now
        Assert.Equal(503, (int)failed.StatusCode);
        string[] shown =
        [
            $"{next} {next.Connections}",
            await failed.Content.ReadAsStringAsync(Ct),
            .. server.Log.Lines.Select(l => $"{l.Text} {l.Error}"),
        ];
        Assert.False(shown.Any(s => s.Contains(Password, StringComparison.Ordinal)), "A password is shown.");
    }
}
