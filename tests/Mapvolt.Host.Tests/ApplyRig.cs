using System.Net.Sockets;
using System.Text.Json;
using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tests;
using Mapvolt.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A server on a data directory of its own, and the desk that changes what it serves. Every change of these tests goes
/// through <see cref="CheckedAsync"/>, which compares the answer with the directory, the maps and the log.
/// </summary>
internal sealed class ApplyRig : IAsyncDisposable
{
    public const string Secret = "Zitrone77";
    public const string Green = "#10a010";
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <summary>The outcomes with which a revision may be left that is not served.</summary>
    private static readonly ChangeOutcome[] _afterStore =
    [
        ChangeOutcome.NotStored,
        ChangeOutcome.NotActivated,
        ChangeOutcome.TwoWriters,
        ChangeOutcome.NotSwitched,
    ];

    private readonly bool _ownDesk;
    private RevisionWriter? _writer;
    private HttpClient? _client;

    /// <param name="ownDesk">
    /// True: the desk has a clock and a store that a test can stop. False: it is the one of the server, for tests over the
    /// socket.
    /// </param>
    public ApplyRig(bool ownDesk = true) => _ownDesk = ownDesk;

    /// <summary>The database without the proxy.</summary>
    public static string Direct => TestDatabase.ConnectionString();

    /// <summary>The database of the documents of schema <c>b</c>. The first configuration reads without it.</summary>
    public StallingProxy Proxy { get; } = new(Direct); // the first one: without a database it skips the test

    public RevisionFolder Folder { get; } = new();
    public CapturedLog Log { get; } = new();
    public ManualClock Clock { get; } = new();

    /// <summary>
    /// Called with the name of each file that is flushed a second time: <c>000002.json</c> when revision 2 exists, and
    /// <c>active</c> when the pointer has been replaced. What it throws is the error of the disk.
    /// </summary>
    public Action<string>? OnFlush { get; set; }

    /// <summary>The map that must always work. Null: the test takes its database away.</summary>
    public string? Map { get; set; } = SwitchHost.Map;

    public WebApplication App { get; private set; } = null!;
    public ChangeDesk Desk { get; private set; } = null!;
    public LiveConfigurations All => App.Services.GetRequiredService<LiveConfigurations>();
    public RevisionGate Gate => App.Services.GetRequiredService<RevisionGate>();
    public long? Served => All.Current is { Revision: > 0 and var number } ? number : null;
    public ActiveRevision Active => Folder.Open().ReadActive();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A file with a connection, and its path.</summary>
    public string Connection(string name, string text)
    {
        Folder.Write($"documents/{name}", text);
        return Folder.File($"documents/{name}");
    }

    /// <summary>The document of schema <c>a</c>, without the proxy.</summary>
    public string Red() => SwitchHost.Document('a', Connection("a", Direct));

    /// <summary>The document of schema <c>b</c>, behind the proxy: another source, table, title and colour.</summary>
    public string Blue() => SwitchHost.Document('b', Connection("b", Proxy.ConnectionString));

    public static string Recoloured(string text, string colour = Green) =>
        text.Replace("#c01010", colour, StringComparison.Ordinal);

    /// <summary>Writes the revisions 1, 2 and so on, each on the one before it. The last one is active.</summary>
    public void Stored(params string[] texts)
    {
        for (var number = 1; number <= texts.Length; number++)
        {
            Folder.WriteRevision(number, number == 1 ? null : number - 1, texts[number - 1]);
        }
        Folder.Write("active", $"{texts.Length}\n");
    }

    /// <summary>Starts a server on what the directory holds.</summary>
    public async Task StartAsync()
    {
        App = MapvoltHost.Build(["serve", "--listen", "127.0.0.1:0", "--data-dir", Folder.Path]);
        var services = App.Services;
        services.GetRequiredService<ILoggerFactory>().AddProvider(Log);
        if (_ownDesk)
        {
            services.GetRequiredService<StartChoice>().Dispose(); // the lock is for the store of the test
            var store = new RevisionStore(Folder.Path)
            {
                SecondFlush = path =>
                {
                    OnFlush?.Invoke(Path.GetFileName(path));
                    RevisionFiles.FlushAgain(path);
                },
            };
            _writer = RevisionFolder.Writer(store);
            Desk = new ChangeDesk(
                store,
                _writer,
                Gate,
                All,
                services.GetRequiredService<ConfigurationFactory>(),
                services.GetRequiredService<IProjection>(),
                services.GetRequiredService<ILogger<ChangeDesk>>(),
                Clock
            );
        }
        else
        {
            Desk = services.GetRequiredService<ChangeDesk>();
        }
        await App.StartAsync(Ct);
        await LoopRig.UntilAsync(() => All.Current is not null || All.Active.State.IsUnreadable, "the server is up");
        _client = new HttpClient { BaseAddress = new Uri(App.Urls.Single()), Timeout = Limit };
    }

    public Task<ChangeAnswer> ApplyAsync(string text, long? baseNumber, Action? meanwhile = null) =>
        CheckedAsync(ct => Desk.ApplyAsync(text, baseNumber, ct), meanwhile);

    public Task<ChangeAnswer> RollbackAsync(long number, Action? meanwhile = null) =>
        CheckedAsync(ct => Desk.RollbackAsync(number, ct), meanwhile);

    /// <summary>
    /// One change. Whatever it says: no file that was there before has changed but <c>active</c>, the answer names what is
    /// served, the server goes on with maps, and neither the answer nor the log has the password. Active: the directory, the server and one line of the log say so. Not
    /// active: the server has the same configuration as before, and the connections of the document are closed.
    /// </summary>
    public async Task<ChangeAnswer> CheckedAsync(
        Func<CancellationToken, Task<ChangeAnswer>> change,
        Action? meanwhile = null
    )
    {
        var (files, before, served, lines) = (Files(), All.Active, Served, Told().Length);
        var answer = await ChangingAsync(change, meanwhile);

        Assert.Empty(files.Except(Files()));
        if (answer.Outcome == ChangeOutcome.Active)
        {
            Assert.Equal((answer.Revision, served), (Served, answer.ComparedWith));
            Assert.Equal(new ActiveRevision(answer.Revision, false), Active);
            Assert.Equal($"Revision {answer.Revision} is active.", Assert.Single(Told()[lines..]));
            Assert.True(answer.NewConnections.IsEmpty, "A connection that is used needs no restart.");
            Assert.Null(Folder.Read(answer.Revision!.Value).Facts.Author);
            Assert.Equal(answer.ContentOf, Folder.Read(answer.Revision.Value).Facts.ContentOf);
        }
        else
        {
            Assert.Same(before, All.Active);
            Assert.Equal(lines, Told().Length);
            Assert.Null(answer.Replaced);
            Assert.Equal(0, answer.LayersOff);
            Assert.False(answer.FlushFailed);
            if (!_afterStore.Contains(answer.Outcome))
            {
                Assert.Equal(files, Files());
            }
            if (!before.Connections.Values.Contains(Proxy.ConnectionString))
            {
                await LoopRig.UntilAsync(() => Proxy.Live == 0, "the connections of the document are closed");
            }
        }
        Assert.True(answer.ActiveNow is null || answer.Outcome == ChangeOutcome.TwoWriters);
        await MapsAsync();
        Shown(answer);
        return answer;
    }

    private static async Task<ChangeAnswer> ChangingAsync(
        Func<CancellationToken, Task<ChangeAnswer>> change,
        Action? meanwhile
    )
    {
        var work = Task.Run(() => change(Ct), Ct); // a test may hold the thread that writes
        meanwhile?.Invoke();
        return await work.WaitAsync(Limit, Ct);
    }

    /// <summary>Nothing that is told holds the password or the place of the directory.</summary>
    public void Shown(ChangeAnswer answer)
    {
        var told = $"{answer} {JsonSerializer.Serialize(answer)}";
        Assert.False(told.Contains(Secret, StringComparison.Ordinal), "The answer shows the password.");
        Assert.DoesNotContain(Folder.Path, answer.Reason ?? "", StringComparison.Ordinal);
        Assert.False(
            Log.Lines.Any(l => $"{l.Text} {l.Error}".Contains(Secret, StringComparison.Ordinal)),
            "The log shows the password."
        );
    }

    /// <summary>What <c>needs_restart</c> of the status says about this desk. The field is never left out.</summary>
    public string NeedsRestart()
    {
        var services = App.Services;
        var answers = new AdminAnswers(
            services.GetRequiredService<RevisionStore>(),
            Gate,
            Desk,
            services.GetRequiredService<StartChoice>().Fault,
            () => All.Active,
            services.GetRequiredService<Secrets>()
        );
        using var status = JsonDocument.Parse(answers.Status().Body);
        return status.RootElement.GetProperty("needs_restart").GetRawText();
    }

    /// <summary>The lines that tell of a new active revision.</summary>
    public string[] Told() =>
        [.. Log.Lines.Select(l => l.Text).Where(t => t.EndsWith(" is active.", StringComparison.Ordinal))];

    /// <summary>The files of the stored revisions with their content, also while <c>active</c> cannot be read.</summary>
    public string[] Files() =>
        [
            .. new DirectoryInfo(Folder.File("revisions"))
                .EnumerateFiles()
                .OrderBy(file => file.Name, StringComparer.Ordinal)
                .Select(file => $"{file.Name} {RevisionFolder.Hash(File.ReadAllBytes(file.FullName))}"),
        ];

    /// <summary>A map of <c>places</c> with the revision that is served. Null: no revision is served, or <see cref="Map"/> is null.</summary>
    public async Task<byte[]?> MapsAsync()
    {
        if (Served is not { } served || Map is null)
        {
            return null;
        }
        var got = await GetAsync(Map);
        Assert.Equal((200, $"{served}"), (got.Status, got.Revision));
        return got.Body;
    }

    public Task<Got> GetAsync(string path) => LeavingAsync(path, Ct);

    /// <summary>The client leaves when the token ends.</summary>
    public async Task<Got> LeavingAsync(string path, CancellationToken ct)
    {
        using var answer = await _client!.GetAsync(path, ct);
        var revision = answer.Headers.TryGetValues("Mapvolt-Revision", out var found) ? found.Single() : null;
        return new Got((int)answer.StatusCode, revision, await answer.Content.ReadAsByteArrayAsync(ct));
    }

    public async Task<Socket> ConnectAsync()
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(Folder.File("admin/socket")), Ct);
        return socket;
    }

    /// <summary>A client of the socket of the server. Each request has its own connection, as each command has.</summary>
    public HttpClient Socket() =>
        new(
            new SocketsHttpHandler
            {
                UseProxy = false,
                PooledConnectionLifetime = TimeSpan.Zero,
                ConnectCallback = async (_, _) => new NetworkStream(await ConnectAsync(), ownsSocket: true),
            }
        )
        {
            BaseAddress = new Uri("http://mapvolt"),
            Timeout = Limit,
        };

    /// <summary>
    /// Ends the server and starts another one on the same directory. Returns the revision that it serves, null for none.
    /// </summary>
    public async Task<long?> StartAgainAsync()
    {
        await StopAsync();
        OnFlush = null;
        await StartAsync();
        Assert.False(All.Active.State.IsUnreadable, "The next start cannot read the active revision.");
        await MapsAsync();
        return Served;
    }

    private async Task StopAsync()
    {
        if (App is not null)
        {
            if (Desk is not null)
            {
                await Desk.DisposeAsync().AsTask().WaitAsync(Limit, CancellationToken.None);
            }
            _client?.Dispose();
            await App.StopAsync(CancellationToken.None).WaitAsync(Limit, CancellationToken.None);
            await App.DisposeAsync().AsTask().WaitAsync(Limit, CancellationToken.None);
            _writer?.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync();
        }
        finally
        {
            Proxy.Dispose();
            Folder.Dispose();
        }
    }
}
