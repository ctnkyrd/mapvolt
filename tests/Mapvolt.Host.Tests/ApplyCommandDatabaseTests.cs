using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Mapvolt.Sources.PostGis.Tests;
using Mapvolt.Testing;
using static Mapvolt.Host.Tests.SwitchHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The same with a database: what is served after the command has ended, and what the command says when it is stopped or
/// the server ends while it works. What it says must be true.
/// </summary>
[Trait("Package", "Admin")]
public sealed partial class ApplyCommandDatabaseTests : IClassFixture<SwitchDatabase>, IDisposable
{
    private const string Secret = "Zitrone77";
    private const string NotSure =
        "The change may or may not be active. Run mapvolt status before you do anything else.\n";
    private const string Gone =
        $"mapvolt: The connection to the server ended, or it took too long to answer. {NotSure}";
    private static readonly TimeSpan _soon = TimeSpan.FromSeconds(10);
    private readonly AdminRig _rig = new();
    private readonly StallingProxy _proxy = new(TestDatabase.ConnectionString());

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _proxy.Dispose();
        _rig.Dispose();
    }

    private string Connection(string name, string text)
    {
        _rig.Folder.Write($"connections/{name}", text);
        return _rig.Folder.File($"connections/{name}");
    }

    /// <summary>
    /// Schema a is active. Schema b lies behind the proxy, and is a file and the stored revision 2. Its deadline is long, so
    /// that nothing ends by itself while a test looks.
    /// </summary>
    private async Task<(HostProcess Host, string File)> ServeAsync()
    {
        var text = Document('b', Connection("b", _proxy.ConnectionString), deadline: 60);
        _rig.Folder.WriteRevision(1, null, Document('a', Connection("a", TestDatabase.ConnectionString())));
        _rig.Folder.WriteRevision(2, 1, text);
        _rig.Folder.Write("active", "1\n");
        _rig.Folder.Write("mapvolt.yaml", text);
        return (await _rig.ServeAsync(), _rig.Folder.File("mapvolt.yaml"));
    }

    private Process Start(params string[] args) => _rig.Start(Path.Combine(AppContext.BaseDirectory, "mapvolt"), args);

    private static string[] Command(string command, string file) =>
        command == "apply" ? ["apply", file, "--base", "1"] : ["rollback", "2"];

    /// <summary>Not a moment is given to the server: the first request after the command has ended gets the new revision.</summary>
    [Fact]
    public async Task What_is_served_after_the_command_is_the_new_revision()
    {
        var (host, file) = await ServeAsync();
        await using var _ = host;
        var red = await PagesAsync("Schema a");
        (string Map, string Page)? blue = null;
        var active = 1;
        for (var round = 0; round < 4; round++)
        {
            var next = Math.Max(3, active + 1); // 2 is stored already
            var applied = await _rig.RunAsync("apply", file, "--base", $"{active}");
            var pages = await PagesAsync("Schema b");
            Assert.Equal((0, ""), (applied.Code, applied.Error));
            Assert.Contains(
                $" and maps are served from it.\nTo undo: mapvolt rollback {active}\n",
                applied.Text,
                StringComparison.Ordinal
            );
            Assert.NotEqual(red.Map, pages.Map);
            Assert.Equal(blue ??= pages, pages);

            var back = await _rig.RunAsync("rollback", "1");
            Assert.Equal(red, await PagesAsync("Schema a"));
            Assert.Equal((0, ""), (back.Code, back.Error));
            Assert.Contains(
                $" It has the content of revision 1 and replaces revision {next}.\nTo undo: mapvolt rollback {next}\n",
                back.Text,
                StringComparison.Ordinal
            );
            active = next + 1;
        }

        async Task<(string Map, string Page)> PagesAsync(string title)
        {
            var map = await GetAsync(Map);
            var page = await GetAsync(Json);
            Assert.Contains(title, await GetAsync(Capabilities), StringComparison.Ordinal);
            return (map, Time().Replace(page, ""));
        }

        async Task<string> GetAsync(string path)
        {
            using var answer = await host.Client.GetAsync(path, Ct);
            Assert.True(answer.IsSuccessStatusCode, $"{path}: {answer.StatusCode}");
            return System.Text.Encoding.Latin1.GetString(await answer.Content.ReadAsByteArrayAsync(Ct));
        }
    }

    /// <summary>
    /// A shell that starts a job in the background lets it ignore Ctrl+C. The command inherits that, so it is started here
    /// with the signal as a terminal gives it.
    /// </summary>
    [Theory]
    [InlineData("apply", "INT")]
    [InlineData("apply", "TERM")]
    [InlineData("rollback", "INT")]
    [InlineData("rollback", "TERM")]
    public async Task A_signal_says_that_the_change_may_be_active_and_frees_the_server(string command, string signal)
    {
        var (host, file) = await ServeAsync();
        await using var _ = host;
        _proxy.Freeze();
        var program = Path.Combine(AppContext.BaseDirectory, "mapvolt");
        string[] asTyped = ["-e", "$SIG{INT} = 'DEFAULT'; exec @ARGV", program, .. Command(command, file)];
        var work = _rig.Start("/usr/bin/perl", asTyped);
        var end = AdminRig.EndAsync(work);
        await LoopRig.UntilAsync(() => _proxy.Accepted > 0, "a table is asked");

        await _rig.RunAsync("/bin/kill", [$"-{signal}", $"{work.Id}"]);

        var ran = await end.WaitAsync(_soon, Ct);
        Assert.NotEqual(0, ran.Code);
        Assert.Equal(("", $"mapvolt: Stopped while the server was still working. {NotSure}"), (ran.Text, ran.Error));
        // Free while the database is still silent: this document needs none.
        _rig.Folder.Write("wrong.yaml", "version: 2\n");
        var wrong = _rig.Folder.File("wrong.yaml");
        await UntilAsync(
            async () => (await _rig.FailsAsync("apply", wrong, "--base", "1")).Contains(" 1 error. "),
            "the server takes the next command"
        );
        _proxy.Thaw();
        Assert.StartsWith("Revision 1 is active", await _rig.AnswerAsync("status"), StringComparison.Ordinal);
        var again = await _rig.RunAsync(Command(command, file));
        Assert.Equal((0, ""), (again.Code, again.Error));
        Assert.Contains("\nRevision 3 is active", again.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("apply", false)]
    [InlineData("apply", true)]
    [InlineData("rollback", false)]
    [InlineData("rollback", true)]
    public async Task A_server_that_ends_during_a_change_is_told_and_starts_with_the_old_revision(
        string command,
        bool isKilled
    )
    {
        var (host, file) = await ServeAsync();
        await using var _ = host;
        _proxy.Freeze();
        var work = AdminRig.EndAsync(Start(Command(command, file)));
        await LoopRig.UntilAsync(() => _proxy.Accepted > 0, "a table is asked");

        await (isKilled ? host.KillAsync() : host.StopAsync());

        var ran = await work.WaitAsync(_soon, Ct);
        var not = command == "apply" ? "Not applied:" : "Not rolled back:";
        var text = isKilled
            ? Gone
            : $"mapvolt: {not} the server is stopping. Run the command again when it has started. Nothing was changed.\n";
        Assert.Equal((1, "", text), (ran.Code, ran.Text, ran.Error));
        _proxy.Thaw();
        await using var next = await _rig.ServeAsync();
        Assert.StartsWith("Revision 1 is active", await _rig.AnswerAsync("status"), StringComparison.Ordinal);
    }

    /// <summary>
    /// The server ends at moments spread over the length of a whole command, killed and stopped in turn. Whatever the command
    /// says then is held against what the next start serves.
    /// </summary>
    [Fact]
    public async Task What_the_command_says_is_true_whenever_the_server_ends()
    {
        const int Rounds = 14;
        var (host, file) = await ServeAsync();
        var clock = Stopwatch.StartNew();
        Assert.Equal(0, (await _rig.RunAsync("apply", file, "--base", "1")).Code);
        var length = clock.Elapsed;
        await host.DisposeAsync();
        long active = 3;
        var said = new List<string>();
        for (var round = 1; round <= Rounds; round++)
        {
            await using var server = await _rig.ServeAsync();
            // The content of 1 and that of 2 in turn, so that there is always something to change.
            var work = _rig.RunAsync("rollback", round % 2 == 0 ? "2" : "1");
            await Task.Delay(length * round / Rounds, Ct);
            await (round % 4 < 2 ? server.KillAsync() : server.StopAsync());

            var ran = await work.WaitAsync(_soon, Ct);

            await using var next = await _rig.ServeAsync();
            var status = await _rig.AnswerAsync("status");
            var now = long.Parse(Number().Match(status).Groups[1].Value, CultureInfo.InvariantCulture);
            if (ran.Code == 0)
            {
                Assert.Equal(now, long.Parse(Number().Match(ran.Text).Groups[1].Value, CultureInfo.InvariantCulture));
                Assert.NotEqual(active, now);
            }
            else
            {
                Assert.Equal((1, ""), (ran.Code, ran.Text));
                var isUnchanged = ran.Error.Contains("Nothing was changed.", StringComparison.Ordinal);
                Assert.True(isUnchanged || ran.Error == Gone, ran.Error);
                Assert.True(!isUnchanged || now == active, $"Round {round}: {now}, not {active}, after: {ran.Error}");
            }
            said.Add(
                ran.Code == 0 ? "active"
                : ran.Error == Gone ? "gone"
                : "unchanged"
            );
            if (now == active)
            {
                // The next round asks for the other content.
                Assert.Equal(0, (await _rig.RunAsync("rollback", round % 2 == 0 ? "2" : "1")).Code);
                now = long.Parse(
                    Number().Match(await _rig.AnswerAsync("status")).Groups[1].Value,
                    CultureInfo.InvariantCulture
                );
            }
            active = now;
        }
        TestContext.Current.TestOutputHelper?.WriteLine(string.Join(' ', said));
    }

    /// <summary>A revision that was stored before the check existed, and one whose table is gone.</summary>
    [Fact]
    public async Task A_rollback_names_a_password_that_is_stored_and_a_table_that_is_gone()
    {
        const string View = "switch_tests_a.gone";
        await using var database = await SwitchDatabase.OpenAsync();
        await SwitchDatabase.RunAsync(database, $"CREATE VIEW {View} AS SELECT id, geom FROM switch_tests_a.places");
        var text = Document('a', Connection("a", $"{TestDatabase.ConnectionString()};SSL Password={Secret}"));
        _rig.Folder.WriteRevision(1, null, string.Concat(Enumerable.Repeat($"# {Secret}\n", 150)) + text);
        _rig.Folder.WriteRevision(2, 1, text.Replace("switch_tests_a.places", View, StringComparison.Ordinal));
        _rig.Folder.WriteRevision(3, 2, text.Replace("Schema a", "Schema b", StringComparison.Ordinal));
        _rig.Folder.Write("active", "3\n");
        await using var host = await _rig.ServeAsync();
        await SwitchDatabase.RunAsync(database, $"DROP VIEW {View}");

        var held = await _rig.AnswerAsync("rollback", "1");
        var gone = await _rig.FailsAsync("rollback", "2");

        Assert.EndsWith(
            "\nLine 100 of revision 1 holds the password of source city_a. Change that password in the database: stored revisions "
                + "are never deleted.\nOnly the first 100 lines are named.\n",
            held,
            StringComparison.Ordinal
        );
        Assert.Equal(100, held.Split(" holds the password of source ").Length - 1); // a limit, as errors have
        Assert.DoesNotContain(Secret, held, StringComparison.Ordinal);
        Assert.StartsWith("mapvolt: Not rolled back: revision 2 no longer fits your database:\n", gone);
        Assert.Contains("places", gone, StringComparison.Ordinal);
        Assert.EndsWith(
            "\nRevision 4 is still active and maps are served from it. Change the database, or get the document with mapvolt "
                + "show 2 > old.yaml, edit it and apply it.\n",
            gone,
            StringComparison.Ordinal
        );
    }

    [GeneratedRegex(@"Revision (\d+) is active")]
    private static partial Regex Number();

    [GeneratedRegex("\"timeStamp\": ?\"[^\"]*\"")]
    private static partial Regex Time();
}
