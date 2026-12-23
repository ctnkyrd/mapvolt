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

    /// <summary>For what must not wait for a silent database: the driver holds such a connection for the deadline.</summary>
    private static readonly TimeSpan _soon = TimeSpan.FromSeconds(4);

    /// <summary>
    /// A part of the first message of the driver. A connection holds its place while the database is silent only from then
    /// on: a driver that is given up while it still connects lets go at once.
    /// </summary>
    private const string LogIn = "application_name";
    private readonly string _direct = TestDatabase.ConnectionString(); // before the folder: without a database it skips
    private readonly RevisionFolder _folder = new();
    private readonly CapturedLog _log = new();
    private readonly ManualClock _clock = new();

    /// <summary>The database of the planned documents. The server itself reads without it, unless a test says so.</summary>
    private readonly StallingProxy _proxy = new(TestDatabase.ConnectionString());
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
            services.GetRequiredService<RevisionWriter>(),
            services.GetRequiredService<RevisionGate>(),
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
        Assert.Contains("EPSG:5254 is not offered", answer.Warnings[0].Message, StringComparison.Ordinal);
        Assert.Contains("layers.places: No spatial index on ", answer.Warnings[1].Message, StringComparison.Ordinal);
        Assert.Equal((2, 0), (answer.Warnings[0].Line, answer.Warnings[1].Line)); // 0: no place in the document
        Assert.True(answer.Errors.IsEmpty && answer.Reason is null);
        Assert.True(answer.Sources.IsEmpty && answer.NewConnections.IsEmpty);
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
        Assert.True(same.Sources.IsEmpty && same.NewConnections.IsEmpty);

        Connection("a", _proxy.ConnectionString);
        var moved = await PlanAsync(text);
        Assert.Equal((ChangeOutcome.Same, "city_a"), (moved.Outcome, Assert.Single(moved.NewConnections)));
        Assert.Empty(moved.Sources);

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
        Assert.Contains(title.Warnings, w =>
            w.Message.Contains("1 layer keeps what is known", StringComparison.Ordinal)
        );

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
        var used = await PlanAsync(title);
        Assert.Equal((ChangeOutcome.Valid, true), (used.Outcome, used.NewConnections.IsEmpty)); // only with Same
        Assert.True(_proxy.Accepted > 0, "The new connection was not used.");

        foreach (var silent in new[] { "Host=127.0.0.1;Port=1;Username=nobody;Database=none", "" })
        {
            Connection("a", silent);
            foreach (var planned in new[] { title, text }) // also unchanged: a restart would take the layers away
            {
                var refused = await PlanAsync(planned);
                Assert.Equal((ChangeOutcome.Invalid, "city_a"), (refused.Outcome, Assert.Single(refused.Sources)));
                Assert.True(refused.Errors.IsEmpty && refused.NewConnections.IsEmpty);
            }
        }
    }

    /// <summary>One field for the two would not tell which source needs a restart and which one a repair.</summary>
    [Fact]
    public async Task The_same_document_names_a_new_connection_and_a_silent_source_apart()
    {
        using var own = new StallingProxy(_direct);
        var text = $$"""
            version: 1
            sources:
              moved: { type: postgis, connection: "file:{{Connection("moved", _direct)}}" }
              silent: { type: postgis, connection: "file:{{Connection("silent", own.ConnectionString)}}" }
            layers:
              one: { source: moved, table: switch_tests_a.places }
              two: { source: silent, table: switch_tests_b.places }
            """;
        await StartAsync(text);
        own.Dispose();
        Connection("moved", _proxy.ConnectionString);

        var answer = await PlanAsync(text);

        Assert.Equal(ChangeOutcome.Same, answer.Outcome);
        Assert.Equal(["moved"], answer.NewConnections);
        Assert.Equal(["silent"], answer.Sources);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("public_url: \"http://maps.example.org\", ", true)]
    [InlineData("public_url: \"https://maps.example.org\", ", false)]
    public async Task Keys_over_plain_HTTP_are_a_warning_in_the_words_of_the_log(string url, bool isWarned)
    {
        const string Words = "access keys travel as plain text";
        string With(string text, string address) =>
            text.Replace("title:", address + "title:", StringComparison.Ordinal)
                .Replace("layers:", "clients: { planning: {} }\nlayers:", StringComparison.Ordinal)
                .Replace("    source:", "    access: { planning: all }\n    source:", StringComparison.Ordinal);
        await StartAsync(With(Document('a', Connection("a", _direct)), ""));
        var logged = Assert.Single(_log.Lines, l => l.Text.Contains(Words, StringComparison.Ordinal)).Text;

        var answer = await PlanAsync(With(Other(), url));

        Assert.Equal(ChangeOutcome.Valid, answer.Outcome);
        var warnings = answer.Warnings.Where(w => w.Message.Contains(Words, StringComparison.Ordinal)).ToArray();
        Assert.Equal(isWarned ? 1 : 0, warnings.Length);
        Assert.All(warnings, w => Assert.Equal(0, w.Line));
        Assert.All(warnings, w => Assert.EndsWith(w.Message, logged, StringComparison.Ordinal));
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

    /// <summary>
    /// A document with a whole key is refused, a cut one is not. The password is the start of every key: if it were hidden
    /// first, the rest of the key would be shown.
    /// </summary>
    [Fact]
    public async Task A_cut_access_key_is_hidden_also_when_a_password_is_a_part_of_it()
    {
        var key = TestKey.Make(new Random(9301)).Key[..^8];
        var reference = Connection("a", $"{_direct};SSL Password={AccessKey.Prefix.TrimEnd('_')}");
        await StartAsync(Document('a', reference).Replace("Schema a", $"Schema {key}", StringComparison.Ordinal));

        var changed = await PlanAsync(Document('a', reference));
        var quoted = await PlanAsync(Document('a', reference).Replace("#c01010", key, StringComparison.Ordinal));

        Assert.Equal((ChangeOutcome.Valid, ChangeOutcome.Invalid), (changed.Outcome, quoted.Outcome));
        Assert.Contains("Schema ***", changed.Changes, StringComparison.Ordinal);
        Assert.Contains("***", Assert.Single(quoted.Errors).Message, StringComparison.Ordinal);
        var rest = key[AccessKey.Prefix.Length..];
        foreach (var answer in new[] { changed, quoted })
        {
            Assert.False(JsonSerializer.Serialize(answer).Contains(rest, StringComparison.Ordinal), "A key is shown.");
        }
    }

    [Fact]
    public async Task A_cut_access_key_in_the_name_of_a_layer_is_hidden_in_the_warnings()
    {
        var key = TestKey.Make(new Random(9302)).Key[..^8];
        await StartAsync(Document('a', Connection("a", _direct)));

        var answer = await PlanAsync(Other().Replace("  places:", $"  {key}:", StringComparison.Ordinal));

        Assert.Equal(ChangeOutcome.Valid, answer.Outcome);
        Assert.Contains("No spatial index on", Assert.Single(answer.Warnings).Message, StringComparison.Ordinal);
        var rest = key[AccessKey.Prefix.Length..];
        Assert.False(JsonSerializer.Serialize(answer).Contains(rest, StringComparison.Ordinal), "A key is shown.");
    }

    [Theory]
    [InlineData("damaged", nameof(ChangeOutcome.PointerDamaged), 1, null)]
    [InlineData("deleted", nameof(ChangeOutcome.PointerDamaged), 1, null)]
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
            case "deleted": // with one revision, the store takes this for a new directory
                File.Delete(_folder.File("active"));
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

    [Theory]
    [InlineData("active", null)]
    [InlineData("revisions/000001.json", 1)]
    [InlineData("revisions/000001.yaml", 1)]
    public async Task A_directory_that_the_server_may_not_read_is_an_answer_and_no_error(string file, int? active)
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "Root may read everything.");
        await StartAsync(Document('a', Connection("a", _direct)));
        var (text, files) = (Other(), _folder.Content());

        _folder.SetReadable(file, false);
        var answer = await _desk.PlanAsync(text, Ct).WaitAsync(_limit, Ct);
        _folder.SetReadable(file, true);

        Assert.Equal((ChangeOutcome.StoreUnreadable, "no permission"), (answer.Outcome, answer.Reason));
        Assert.Equal((1L, (long?)active), (answer.ComparedWith, answer.Revision));
        Assert.Equal(_folder.Content(), files);
        Assert.Equal(ChangeOutcome.Valid, (await PlanAsync(text)).Outcome);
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
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.WaitAsync(_soon, Ct));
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

    /// <summary>
    /// A read that was given up still holds its connection while the database is silent. The next compile waits for it, or
    /// there would be the connections of three. Whoever is refused before the compile does not free the way.
    /// </summary>
    [Fact]
    public async Task The_next_plan_opens_nothing_while_a_silent_database_holds_a_connection_of_the_last_one()
    {
        await StartAsync(Document('a', Connection("a", $"{_direct};SSL Password={Secret}")));
        var text = Document('b', Connection("b", _proxy.ConnectionString), deadline: 60);
        _proxy.FreezeWhenClientSends(LogIn);
        using var client = new CancellationTokenSource();
        var left = _desk.PlanAsync(text, client.Token);
        await _proxy.Frozen.WaitAsync(_limit, Ct);
        await client.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.WaitAsync(_soon, Ct));
        var asked = _proxy.Accepted;

        Assert.Equal(ChangeOutcome.HoldsPassword, await OutcomeAsync($"# {Secret}\n{text}"));
        Assert.Equal(ChangeOutcome.Invalid, await OutcomeAsync("version: 2\n"));
        for (var i = 0; i < 2; i++) // the second one finds that the first has not freed the way either
        {
            var refused = _desk.PlanAsync(text, Ct);
            await SilentRig.SettleAsync();
            Assert.False(refused.IsCompleted);
            _clock.Advance(ChangeDesk.Limit);
            Assert.Equal(ChangeOutcome.NotSettled, (await refused.WaitAsync(_soon, Ct)).Outcome);
        }
        var next = _desk.PlanAsync(text, Ct);
        await SilentRig.SettleAsync();
        Assert.Equal((false, asked), (next.IsCompleted, _proxy.Accepted));

        _proxy.Thaw();
        Assert.Equal(ChangeOutcome.Valid, (await next.WaitAsync(_limit, Ct)).Outcome);
        Assert.True(_proxy.Accepted > asked);
        await ClosedAsync();

        async Task<ChangeOutcome> OutcomeAsync(string planned) =>
            (await _desk.PlanAsync(planned, Ct).WaitAsync(_soon, Ct)).Outcome;
    }

    /// <summary>The first source that fails ends the questions to the others, and one of those is silent.</summary>
    [Fact]
    public async Task A_first_plan_that_is_refused_leaves_the_same_wait_and_a_stop_does_not_share_it()
    {
        await StartAsync(null);
        using var broken = new StallingProxy(_direct);
        _proxy.FreezeWhenClientSends(LogIn);
        broken.Freeze();
        var refused = _desk.PlanAsync(
            $$"""
            version: 1
            limits: { deadline: 60s }
            sources:
              broken: { type: postgis, connection: "file:{{Connection("broken", broken.ConnectionString)}}" }
              silent: { type: postgis, connection: "file:{{Connection("silent", _proxy.ConnectionString)}}" }
            layers:
              one: { source: broken, table: switch_tests_a.places }
              two: { source: silent, table: switch_tests_b.places }
            """,
            Ct
        );
        await _proxy.Frozen.WaitAsync(_limit, Ct);
        await LoopRig.UntilAsync(() => broken.Accepted > 0, "both databases are asked");
        broken.Dispose();
        var answer = await refused.WaitAsync(_soon, Ct);
        Assert.Equal(ChangeOutcome.Invalid, answer.Outcome);
        Assert.Contains("Source broken", answer.Reason, StringComparison.Ordinal);
        var asked = _proxy.Accepted;

        var next = _desk.PlanAsync(Other(), Ct);
        await SilentRig.SettleAsync();
        Assert.Equal((false, asked), (next.IsCompleted, _proxy.Accepted));
        await _desk.StopAsync().WaitAsync(_soon, Ct);
        Assert.Equal(ChangeOutcome.Stopping, (await next.WaitAsync(_soon, Ct)).Outcome);
        Assert.Equal(asked, _proxy.Accepted);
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
