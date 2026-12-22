using System.Text.Json;
using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tests;
using Mapvolt.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.SwitchHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// <c>plan</c> in a running server, without the socket: what it answers, and that it changes nothing. Every plan of these
/// tests is checked for the second part, see <see cref="PlanAsync"/>.
/// </summary>
public sealed class PlanTests : IClassFixture<SwitchDatabase>, IAsyncLifetime
{
    private const string Secret = "Zitrone77";
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(10);
    private static readonly string _direct = TestDatabase.ConnectionString();
    private readonly RevisionFolder _folder = new();
    private readonly CapturedLog _log = new();
    private readonly ManualClock _clock = new();

    /// <summary>The database of the planned documents. The server itself reads without it, unless a test says so.</summary>
    private readonly StallingProxy _proxy = new(_direct);
    private WebApplication _app = null!;
    private ChangeDesk _desk = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private LiveConfigurations All => _app.Services.GetRequiredService<LiveConfigurations>();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_desk is not null)
        {
            await _desk.DisposeAsync().AsTask().WaitAsync(_limit);
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }
        _proxy.Dispose();
        _folder.Dispose();
    }

    /// <summary>A file with a connection, and its path.</summary>
    private string Connection(string name, string text)
    {
        _folder.Write($"documents/{name}", text);
        return _folder.File($"documents/{name}");
    }

    /// <summary>Another document: the other schema, behind the proxy.</summary>
    private string Other() => Document('b', Connection("b", _proxy.ConnectionString));

    private void Activate(string text)
    {
        _folder.WriteRevision(1, null, text);
        _folder.Write("active", "1\n");
    }

    /// <param name="active">The text of revision 1. Null: no revision, or what the test has written.</param>
    private async Task StartAsync(string? active, bool isLoaded = true)
    {
        if (active is not null)
        {
            Activate(active);
        }
        _app = MapvoltHost.Build(["serve", "--listen", "127.0.0.1:0", "--data-dir", _folder.Path]);
        var services = _app.Services;
        services.GetRequiredService<ILoggerFactory>().AddProvider(_log);
        _desk = new ChangeDesk(
            new RevisionStore(_folder.Path),
            All,
            services.GetRequiredService<ConfigurationFactory>(),
            services.GetRequiredService<IProjection>(),
            services.GetRequiredService<ILogger<ChangeDesk>>(),
            _clock
        );
        if (isLoaded)
        {
            await _app.StartAsync(Ct);
            await LoopRig.UntilAsync(
                () => All.Current is not null || All.Active.State.IsUnreadable,
                "the server is up"
            );
        }
    }

    /// <summary>
    /// One plan. Whatever it says, the directory, the active configuration and its snapshot stay, the connections of the
    /// document are closed, no line tells of a change, and no answer or line holds the password.
    /// </summary>
    private async Task<ChangeAnswer> PlanAsync(string text, Action? meanwhile = null)
    {
        var (files, active, snapshot) = (_folder.Content(), All.Active, All.Current);

        var work = _desk.PlanAsync(text, Ct);
        meanwhile?.Invoke();
        var answer = await work.WaitAsync(_limit, Ct);

        Assert.Equal(files, _folder.Content());
        Assert.Same(active, All.Active);
        Assert.Same(snapshot, All.Current);
        await ClosedAsync();
        Assert.Null(answer.Replaced ?? answer.ContentOf);
        Assert.Null(answer.SinceBase);
        Assert.False(answer.FlushFailed);
        string[] shown =
        [
            $"{answer} {JsonSerializer.Serialize(answer)}",
            .. _log.Lines.Select(l => $"{l.Text} {l.Error}"),
        ];
        Assert.False(shown.Any(s => s.Contains(Secret, StringComparison.Ordinal)), "The password is shown.");
        Assert.DoesNotContain(_log.Lines, l => l.Text.Contains("is active", StringComparison.Ordinal));
        return answer;
    }

    private Task ClosedAsync() =>
        LoopRig.UntilAsync(() => _proxy.Live == 0, "the connections of the document are closed");

    [Fact]
    public async Task A_valid_document_is_compared_with_the_active_one_and_a_second_plan_says_the_same()
    {
        var old = Document('a', Connection("a", _direct), slow: true);
        await StartAsync(old);
        var text = Other().Replace("title:", "crs: [EPSG:5254], title:", StringComparison.Ordinal);

        var answer = await PlanAsync(text);

        Assert.Equal((ChangeOutcome.Valid, 1L, null), (answer.Outcome, answer.ComparedWith, answer.Revision));
        var (before, after) = (RevisionFolder.Document(old), RevisionFolder.Document(text));
        Assert.Equal(DocumentComparison.Describe(DocumentComparison.Compare(before, after), 0), answer.Changes);
        Assert.Equal("Clients lose:\n  layer \"slow\"", answer.Losses);
        Assert.Equal(2, answer.Warnings.Length); // of the document, then of the tables
        Assert.Contains("EPSG:5254 is not offered", answer.Warnings[0], StringComparison.Ordinal);
        Assert.Contains("layers.places: No spatial index on ", answer.Warnings[1], StringComparison.Ordinal);
        Assert.True(answer.Errors.IsEmpty && answer.Sources.IsEmpty && answer.Reason is null);
        Assert.True(_proxy.Accepted > 0, "The tables were not checked.");
        var again = await PlanAsync(text);
        Assert.Equal(JsonSerializer.Serialize(answer), JsonSerializer.Serialize(again));
    }

    [Fact]
    public async Task Without_a_revision_everything_is_new_and_a_silent_source_refuses_the_document()
    {
        await StartAsync(null);

        var answer = await PlanAsync(Other());

        Assert.Equal((ChangeOutcome.Valid, null), (answer.Outcome, answer.ComparedWith));
        Assert.Contains("+ places", answer.Changes, StringComparison.Ordinal);
        Connection("b", "Host=127.0.0.1;Port=1;Username=nobody;Database=none;Password=" + Secret);
        var silent = await PlanAsync(Document('b', _folder.File("documents/b")));
        Assert.Equal(ChangeOutcome.Invalid, silent.Outcome);
        Assert.Contains("the database does not answer", silent.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_same_document_is_checked_against_the_tables_all_the_same()
    {
        await using var database = await SwitchDatabase.OpenAsync();
        await SwitchDatabase.RunAsync(database, "CREATE VIEW switch_tests_a.passing AS TABLE switch_tests_a.places");
        var text =
            Document('a', Connection("a", _direct))
            + "\n  passing: { source: city_a, table: switch_tests_a.passing, key: [id] }\n";
        await StartAsync(text);

        var same = await PlanAsync("# a comment\n" + text);
        Assert.Equal((ChangeOutcome.Same, 1L), (same.Outcome, same.ComparedWith));
        Assert.StartsWith("No change. The documents say the same", same.Changes, StringComparison.Ordinal);
        Assert.Empty(same.Sources);

        Connection("a", _proxy.ConnectionString);
        var moved = await PlanAsync(text);
        Assert.Equal((ChangeOutcome.Same, "city_a"), (moved.Outcome, Assert.Single(moved.Sources)));

        await SwitchDatabase.RunAsync(database, "DROP VIEW switch_tests_a.passing");
        var broken = await PlanAsync(text);
        Assert.Equal(ChangeOutcome.Invalid, broken.Outcome);
        Assert.Contains("passing", Assert.Single(broken.Errors).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wrong_document_gives_the_errors_of_the_reader_and_a_wrong_table_its_place()
    {
        await StartAsync(Document('a', Connection("a", _direct)));
        var good = Other();
        string[] wrong =
        [
            "",
            "version: 2\n",
            "version: 1\nlayers: [",
            "version: 1\nserver: { titel: x, colour: y }\n",
            good.Replace("source: city_b", "source: city_c", StringComparison.Ordinal),
            good.Replace("#1040c0", "blue-ish", StringComparison.Ordinal),
        ];
        foreach (var text in wrong)
        {
            var answer = await PlanAsync(text);

            Assert.Equal(ChangeOutcome.Invalid, answer.Outcome);
            var errors = ConfigurationDocument.Parse(text).Errors;
            Assert.NotEmpty(errors);
            Assert.Equal(errors.Select(e => new ErrorLine(e.Line, e.Column, e.Message)), answer.Errors);
            Assert.True(answer.Changes is null && answer.Losses is null);
        }
        Assert.Equal(0, _proxy.Accepted);

        var lost = await PlanAsync(
            good.Replace("switch_tests_b.places", "switch_tests_b.lost", StringComparison.Ordinal)
        );
        var line = Assert.Single(lost.Errors);
        Assert.Equal((ChangeOutcome.Invalid, 6), (lost.Outcome, line.Line));
        Assert.Contains("switch_tests_b.lost", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_silent_source_stops_only_the_changes_that_need_it()
    {
        using var own = new StallingProxy(_direct);
        var text = Document('a', Connection("a", own.ConnectionString));
        await StartAsync(text);
        own.Dispose();

        var title = await PlanAsync(text.Replace("Schema a", "Another title", StringComparison.Ordinal));
        Assert.Equal((ChangeOutcome.Valid, "city_a"), (title.Outcome, Assert.Single(title.Sources)));
        Assert.Contains(title.Warnings, w => w.Contains("1 layer keeps what is known", StringComparison.Ordinal));

        var layer = await PlanAsync(Document('a', _folder.File("documents/a"), slow: true));
        Assert.Equal(ChangeOutcome.Invalid, layer.Outcome);
        Assert.Contains(
            "layers.slow: this layer is new",
            Assert.Single(layer.Errors).Message,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task New_content_in_the_file_of_a_connection_is_used_unless_it_leads_to_a_silent_database()
    {
        var text = Document('a', Connection("a", _direct));
        await StartAsync(text);
        var title = text.Replace("Schema a", "Another title", StringComparison.Ordinal);

        Connection("a", _proxy.ConnectionString);
        Assert.Equal(ChangeOutcome.Valid, (await PlanAsync(title)).Outcome);
        Assert.True(_proxy.Accepted > 0, "The new connection was not used.");

        foreach (var silent in new[] { "Host=127.0.0.1;Port=1;Username=nobody;Database=none", "" })
        {
            Connection("a", silent);
            var refused = await PlanAsync(title);
            Assert.Equal((ChangeOutcome.Invalid, "city_a"), (refused.Outcome, Assert.Single(refused.Sources)));
            Assert.Empty(refused.Errors);
        }
    }

    [Fact]
    public async Task A_document_with_a_password_is_refused_before_a_table_is_asked()
    {
        await StartAsync(Document('a', Connection("a", $"{_direct};SSL Password={Secret}")));
        var clean = Other();
        Assert.Equal(ChangeOutcome.Valid, (await PlanAsync(clean)).Outcome);
        var asked = _proxy.Accepted;

        foreach (
            var (source, file) in new[]
            {
                ("city_a", ""),
                ("city_b", $"{_proxy.ConnectionString};SSL Password=x{Secret}"),
            }
        )
        {
            Connection("b", file == "" ? _proxy.ConnectionString : file);
            var answer = await PlanAsync(clean + $"\n\n# was: {(file == "" ? "" : "x")}{Secret}\n");
            Assert.Equal(ChangeOutcome.HoldsPassword, answer.Outcome);
            Assert.Contains(source, answer.Sources);
            Assert.Equal(clean.Split('\n').Length + 2, Assert.Single(answer.Errors).Line);
        }
        Assert.Equal(asked, _proxy.Accepted);

        var quoted = await PlanAsync(clean.Replace("#1040c0", Secret, StringComparison.Ordinal));
        Assert.Contains("***", Assert.Single(quoted.Errors).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_password_in_the_active_revision_is_hidden_in_what_changes_and_what_is_lost()
    {
        var reference = Connection("a", $"{_direct};SSL Password={Secret}");
        await StartAsync(
            Document('a', reference)
                .Replace("Schema a", $"Schema {Secret}", StringComparison.Ordinal)
                .Replace("default: {", $"{Secret}: {{", StringComparison.Ordinal)
        );

        var answer = await PlanAsync(Document('a', reference));

        Assert.Equal(ChangeOutcome.Valid, answer.Outcome);
        Assert.Contains("Schema ***", answer.Changes, StringComparison.Ordinal);
        Assert.Contains("style \"***\" of places", answer.Losses, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("damaged", nameof(ChangeOutcome.PointerDamaged), 1, null)]
    [InlineData("a folder", nameof(ChangeOutcome.PointerIsFolder), 1, null)]
    [InlineData("another revision", nameof(ChangeOutcome.NeedsRestart), 1, 2)]
    [InlineData("a changed byte", nameof(ChangeOutcome.ActiveUnreadable), 1, 1)]
    [InlineData("damaged from the start", nameof(ChangeOutcome.PointerDamaged), null, null)]
    [InlineData("repaired after the start", nameof(ChangeOutcome.NeedsRestart), null, 1)]
    [InlineData("still loading", nameof(ChangeOutcome.Starting), null, null)]
    public async Task Nothing_is_compared_when_the_server_does_not_serve_what_the_directory_says(
        string what,
        string outcome,
        int? served,
        int? active
    )
    {
        var text = Document('a', Connection("a", _direct));
        Activate(text);
        if (what.EndsWith("the start", StringComparison.Ordinal))
        {
            _folder.Write("active", "x");
        }
        await StartAsync(null, isLoaded: what != "still loading");
        switch (what)
        {
            case "damaged":
                _folder.Write("active", "x");
                break;
            case "a folder":
                File.Delete(_folder.File("active"));
                Directory.CreateDirectory(_folder.File("active"));
                break;
            case "another revision":
                _folder.WriteRevision(2, 1, text);
                _folder.Write("active", "2\n");
                break;
            case "a changed byte":
                _folder.Write(RevisionFolder.Yaml(1), text + " ");
                break;
            case "repaired after the start":
                _folder.Write("active", "1\n");
                break;
        }

        var answer = await PlanAsync(Other());

        Assert.Equal(
            (outcome, (long?)served, (long?)active),
            ($"{answer.Outcome}", answer.ComparedWith, answer.Revision)
        );
        Assert.Equal(outcome == nameof(ChangeOutcome.ActiveUnreadable), answer.Reason is not null);
        Assert.DoesNotContain(_folder.Path, answer.Reason ?? "", StringComparison.Ordinal);
        Assert.Equal(0, _proxy.Accepted);
    }

    [Fact]
    public async Task One_plan_at_a_time_and_neither_a_client_that_leaves_nor_a_stop_waits_for_the_database()
    {
        await StartAsync(Document('a', Connection("a", _direct)));
        var (text, first) = (Other(), All.Active);
        _proxy.Freeze();
        using var client = new CancellationTokenSource();
        var left = _desk.PlanAsync(text, client.Token);
        await LoopRig.UntilAsync(() => _proxy.Accepted > 0, "the first plan asks the database");

        Assert.Equal(ChangeOutcome.Running, (await _desk.PlanAsync("", Ct).WaitAsync(_limit, Ct)).Outcome);
        await client.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.WaitAsync(_limit, Ct));
        _proxy.Thaw(); // to a database that stays silent, the driver holds its connection for 10 s more
        await ClosedAsync();
        _proxy.Freeze();

        var asked = _proxy.Accepted;
        var stopped = _desk.PlanAsync(text, Ct);
        await LoopRig.UntilAsync(() => _proxy.Accepted > asked, "the second plan asks the database");
        await _desk.StopAsync().WaitAsync(_limit, Ct);
        Assert.Equal(ChangeOutcome.Stopping, (await stopped.WaitAsync(_limit, Ct)).Outcome);
        _proxy.Thaw();
        Assert.Equal(ChangeOutcome.Stopping, (await PlanAsync(text)).Outcome);
        Assert.Same(first, All.Active);
    }

    /// <summary>The two minutes are for both: what the wait has used is missing for the compile.</summary>
    [Fact]
    public async Task The_wait_for_the_old_configuration_and_the_compile_share_two_minutes()
    {
        var text = Document('a', Connection("a", $"{_direct};SSL Password={Secret}"));
        await StartAsync(text);
        _folder.WriteRevision(2, 1, text);
        _folder.Write("active", "2\n");
        var end = new TaskCompletionSource();
        var request = All.Wrap(_ => end.Task)(new DefaultHttpContext()); // it keeps revision 1 open
        All.Switch(await BuildAsync(_app.Services, 2, text));
        var (planned, tick) = (Other(), TimeSpan.FromTicks(1));

        Assert.Equal(ChangeOutcome.HoldsPassword, (await PlanAsync($"# {Secret}\n{planned}")).Outcome); // at once
        var unsettled = await PlanAsync(planned, () => _clock.Advance(TimeSpan.FromSeconds(120)));
        Assert.Equal((ChangeOutcome.NotSettled, 2L), (unsettled.Outcome, unsettled.ComparedWith));
        Assert.Equal(0, _proxy.Accepted);

        _proxy.Freeze();
        var work = _desk.PlanAsync(planned, Ct);
        _clock.Advance(TimeSpan.FromSeconds(100));
        end.SetResult();
        await request;
        await LoopRig.UntilAsync(() => _proxy.Accepted > 0, "the plan asks the database");
        _clock.Advance(TimeSpan.FromSeconds(20) - tick);
        await SilentRig.SettleAsync();
        Assert.False(work.IsCompleted);
        _clock.Advance(tick);
        Assert.Equal(ChangeOutcome.TooSlow, (await work.WaitAsync(_limit, Ct)).Outcome);
        _proxy.Thaw();
        await ClosedAsync();
    }
}
