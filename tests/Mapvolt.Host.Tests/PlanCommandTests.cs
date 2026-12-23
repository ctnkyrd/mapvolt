using System.Diagnostics;
using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Mapvolt.Sources.PostGis.Tests;
using Mapvolt.Testing;
using static Mapvolt.Host.Tests.SwitchHost;

namespace Mapvolt.Host.Tests;

/// <summary><c>mapvolt plan</c> from its command line to a real server and back. The program runs in its own process.</summary>
[Trait("Package", "Admin")]
public sealed class PlanCommandTests : IDisposable
{
    private const string Checked = "Tables, columns and styles were checked. No map was drawn.\n";
    private const string Titled = "version: 1\nserver: { title: Two }\n";
    private readonly AdminRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static async Task<(int Code, string Output, string Error)> OfAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        return (await Cli.RunAsync(args, output, error), output.ToString(), error.ToString());
    }

    private const string NoDocument =
        "plan needs a document, for example mapvolt plan mapvolt.yaml. Write - to read standard input.";
    private const string Twice =
        "--data-dir is given more than once. A command takes one data directory: remove all but one.";
    private const string Base = "--base is an option of apply only.";
    private const string OneDocument = "plan takes one document and --data-dir only.";
    private const string Config =
        $"--config is an option of serve. {OneDocument} A server started with --config takes no commands.";
    private const string Listen = $"--listen is an option of serve and health. {OneDocument}";

    [Theory]
    [InlineData("plan", NoDocument)]
    [InlineData("plan|", NoDocument)]
    [InlineData("plan|--data-dir|hunter2", NoDocument)]
    [InlineData("--data-dir=hunter2|plan", NoDocument)]
    [InlineData("plan|hunter2|--base|41", Base)]
    [InlineData("plan|--base=hunter2|-", Base)]
    [InlineData("plan|-|--data-dir|hunter2|--data-dir|hunter2", Twice)]
    [InlineData("--data-dir|hunter2|plan|-|--data-dir=hunter2", Twice)]
    [InlineData("plan|a.yaml|hunter2", OneDocument)]
    [InlineData("plan|-|-", OneDocument)]
    [InlineData("plan|a.yaml|hunter2|c", OneDocument)]
    [InlineData("plan|--hunter2|a.yaml", OneDocument)]
    [InlineData("plan|a.yaml|--hunter2=1", OneDocument)]
    [InlineData("plan|-hunter2", OneDocument)]
    [InlineData("plan|a.yaml|--config|hunter2", Config)]
    [InlineData("--config=hunter2|plan|a.yaml", Config)]
    [InlineData("plan|--listen|hunter2|a.yaml", Listen)]
    [InlineData("--listen|hunter2|plan|a.yaml", Listen)]
    public async Task Wrong_use_is_64_and_repeats_no_value(string args, string text) =>
        Assert.Equal((64, "", $"mapvolt: {text}\n"), await OfAsync(args.Split('|')));

    [Theory]
    [InlineData("plan|a.yaml|--data-dir")]
    [InlineData("plan|a.yaml|--data-dir=")]
    public async Task A_folder_that_is_forgotten_is_64(string args)
    {
        var (code, output, error) = await OfAsync(args.Split('|'));

        Assert.Equal((64, ""), (code, output));
        Assert.StartsWith("mapvolt: --data-dir needs a value", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("plan|a b.yaml", "/var/lib/mapvolt")]
    [InlineData("plan|-", "/var/lib/mapvolt")]
    [InlineData("plan|--data-dir|d|a.yaml", "d")]
    [InlineData("plan|a.yaml|--data-dir=d", "d")]
    [InlineData("--data-dir|d|plan|-", "d")]
    public void The_document_and_the_folder_stand_in_any_order(string args, string folder)
    {
        var line = CommandLine.Parse(args.Split('|'), _ => null);

        Assert.Equal(("Plan", folder), ($"{line.Command}", line.DataDirectory));
        Assert.Equal(CommandKind.Help, CommandLine.Parse([.. args.Split('|'), "--help"], _ => null).Command);
    }

    /// <summary>Without a layer nothing asks a database, so this is the whole way with every word.</summary>
    [Fact]
    public async Task A_plan_says_what_changes_and_leaves_the_folder_as_it_was()
    {
        await using var host = await _rig.ServeAsync(untilReady: false);
        _rig.Folder.Write("my maps.yaml", Titled);
        var file = _rig.Folder.File("my maps.yaml");
        var files = _rig.Folder.Content();
        var changes = DocumentComparison.Describe(
            DocumentComparison.Compare(RevisionFolder.Document("version: 1\n"), RevisionFolder.Document(Titled)),
            0
        );
        var first =
            $"Compared with no revision: none is active yet.\n\n{changes}\n\nValid. Nothing has changed yet.\n{Checked}";

        Assert.Equal($"{first}To activate: mapvolt apply \"{file}\"\n", await _rig.AnswerAsync("plan", file));
        Assert.Equal(
            $"{first}To activate: mapvolt apply \"{file}\" --data-dir {_rig.Data}\n",
            await _rig.AnswerAsync("plan", file, "--data-dir", _rig.Data)
        );
        var ran = await AdminRig.EndAsync(Start("plan", "-"), RevisionBytes(Titled));
        Assert.Equal(
            (0, $"{first}To activate, run the same command with apply in place of plan.\n", ""),
            (ran.Code, ran.Text, ran.Error)
        );
        Assert.Equal(files, _rig.Folder.Content());
        Assert.DoesNotContain("Revision 1", await host.StopAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_active_document_is_nothing_to_apply_and_a_broken_folder_is_named()
    {
        _rig.Folder.WriteRevision(1, null, Titled);
        _rig.Folder.Write("active", "1\n");
        _rig.Folder.Write("mapvolt.yaml", "# again\n" + Titled);
        var file = _rig.Folder.File("mapvolt.yaml");
        await using var host = await _rig.ServeAsync();

        Assert.Equal(
            "No change. The documents say the same; only comments or layout may differ.\nValid. Nothing to apply.\n"
                + Checked,
            await _rig.AnswerAsync("plan", file)
        );
        _rig.Folder.Write("active", "x");
        Assert.Equal(
            "mapvolt: Not compared: the file 'active' is damaged or missing, so it is not known which revision is live. Choose "
                + "the one that should be live: run mapvolt history, then mapvolt rollback N. Nothing was changed.\n",
            await _rig.FailsAsync("plan", file)
        );
    }

    [Fact]
    public async Task Without_a_server_the_command_says_how_to_reach_one()
    {
        _rig.Folder.Write("mapvolt.yaml", Titled);

        Assert.Equal(AdminRig.NoServer(_rig.Data), await _rig.FailsAsync("plan", _rig.Folder.File("mapvolt.yaml")));
        // To see this one, no server is needed.
        Assert.Equal(
            "mapvolt: Not compared: /nowhere/mapvolt.yaml cannot be read: it does not exist.\n",
            await _rig.FailsAsync("plan", "/nowhere/mapvolt.yaml")
        );
    }

    /// <summary>
    /// The first plan with a database that is silent: there is no layer that could keep what is known. The database has the
    /// name of the source here, so the text may have <c>***</c> for both.
    /// </summary>
    [Fact]
    public async Task A_first_plan_with_a_silent_source_says_so_and_never_0_errors()
    {
        _rig.Folder.Write("connection", "Host=127.0.0.1;Port=1;Username=nobody;Database=city");
        _rig.Folder.Write(
            "mapvolt.yaml",
            $$"""
            version: 1
            sources: { city: { type: postgis, connection: "file:{{_rig.Folder.File("connection")}}" } }
            layers: { wells: { source: city, table: t.wells } }
            """
        );
        await using var host = await _rig.ServeAsync(untilReady: false);

        var error = await _rig.FailsAsync("plan", _rig.Folder.File("mapvolt.yaml"));

        Assert.StartsWith(
            "mapvolt: Not compared: source city cannot be checked. Source ",
            error,
            StringComparison.Ordinal
        );
        Assert.Contains(", layer wells: the database does not answer", error, StringComparison.Ordinal);
        Assert.EndsWith(" Nothing was changed.\n", error, StringComparison.Ordinal);
    }

    /// <summary>A pipe has no length and no end that is known. The command reads one, and stops after 4 MB.</summary>
    [Fact]
    public async Task A_pipe_is_read_and_one_without_an_end_is_left()
    {
        await using var host = await _rig.ServeAsync(untilReady: false);
        var program = Path.Combine(AppContext.BaseDirectory, "mapvolt");

        var pipe = await _rig.RunAsync("/bin/sh", ["-c", "echo 'version: 2' | cat | \"$0\" plan -", program]);
        Assert.Equal((1, ""), (pipe.Code, pipe.Text));
        Assert.StartsWith("mapvolt: Not valid: 1 error. Nothing was changed.\nstandard input:1:", pipe.Error);

        const string Large = "is larger than 4 MB, the most a document may have. Nothing was changed.\n";
        var endless = await _rig.RunAsync("/bin/sh", ["-c", "yes 2>/dev/null | \"$0\" plan -", program]);
        Assert.Equal(
            (1, "", $"mapvolt: Not compared: standard input {Large}"),
            (endless.Code, endless.Text, endless.Error)
        );
        Assert.Equal($"mapvolt: Not compared: /dev/zero {Large}", await _rig.FailsAsync("plan", "/dev/zero"));
    }

    /// <summary>One reader for both: whoever repairs a document for <c>plan</c> has repaired it for a start with it.</summary>
    [Fact]
    public async Task A_wrong_document_has_the_errors_of_a_start_with_it()
    {
        const string Good = """
            version: 1
            server: { title: "Karte" }
            limits: { deadline: 5s }
            clients: { planning: {} }
            sources: { city: { type: postgis, connection: "env:PLAN_TESTS_NOT_SET" } }
            layers:
              parcels:
                source: city
                table: t.parcels
                access: { planning: all }
                styles: { default: { rules: [ { fill: "#c01010" } ] } }
            """;
        List<string> wrong = ["", " ", "\0", "\uFEFFversion: 2\n", "version: 1\r\nlayers: [\r\n", "- a", "a: &a [*a]"];
        var random = new Random(1107);
        string[] parts = [":", "}", "\"", "\t", "\n", "- ", "&a ", "*a", "ı", "\u202e", "'", "99999999999999999999"];
        while (wrong.Count < 60)
        {
            var at = random.Next(Good.Length);
            var text =
                random.Next(2) == 0
                    ? Good.Insert(at, parts[random.Next(parts.Length)])
                    : Good.Remove(at, Math.Min(random.Next(1, 12), Good.Length - at));
            if (!ConfigurationDocument.Parse(text).IsValid)
            {
                wrong.Add(text);
            }
        }
        await using var host = await _rig.ServeAsync(untilReady: false);
        var file = _rig.Folder.File("wrong.yaml");
        var other = Directory.CreateDirectory(_rig.Folder.File("other")).FullName;
        foreach (var text in wrong)
        {
            _rig.Folder.Write("wrong.yaml", text);
            var lines = Assert
                .Throws<StartupRefusedException>(() =>
                    MapvoltHost.Build(["serve", "--listen", "127.0.0.1:0", "--data-dir", other, "--config", file])
                )
                .Lines.Select(l => Draft.Visible(l))
                .ToArray();

            var count = lines.Length == 1 ? "1 error" : $"{lines.Length} errors";
            Assert.Equal(
                (1, "", $"mapvolt: Not valid: {count}. Nothing was changed.\n{string.Join('\n', lines)}\n"),
                await OfAsync("plan", file, "--data-dir", _rig.Data)
            );
        }
    }

    private Process Start(params string[] args) => _rig.Start(Path.Combine(AppContext.BaseDirectory, "mapvolt"), args);

    private static byte[] RevisionBytes(string text) => System.Text.Encoding.UTF8.GetBytes(text);
}

/// <summary>The same with a database: a plan that takes time, and one with warnings and a silent source.</summary>
[Trait("Package", "Admin")]
public sealed class PlanCommandDatabaseTests : IClassFixture<SwitchDatabase>, IDisposable
{
    private const string Secret = "Zitrone77";
    private readonly AdminRig _rig = new();
    private readonly StallingProxy _proxy = new(TestDatabase.ConnectionString());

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
    /// Schema a is active, and schema b behind the proxy is what a test plans. Its deadline is long, so that no plan of a
    /// silent database ends by itself while a test looks.
    /// </summary>
    private async Task<(HostProcess Host, string File)> ServeAsync()
    {
        _rig.Folder.WriteRevision(1, null, Document('a', Connection("a", TestDatabase.ConnectionString()), slow: true));
        _rig.Folder.Write("active", "1\n");
        _rig.Folder.Write("mapvolt.yaml", Document('b', Connection("b", _proxy.ConnectionString), deadline: 60));
        return (await _rig.ServeAsync(), _rig.Folder.File("mapvolt.yaml"));
    }

    private Process Start(params string[] args) => _rig.Start(Path.Combine(AppContext.BaseDirectory, "mapvolt"), args);

    [Fact]
    public async Task A_plan_with_warnings_ends_with_2_and_tells_what_clients_lose()
    {
        var (host, file) = await ServeAsync();
        await using var _ = host;
        var text = await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken);
        _rig.Folder.Write("mapvolt.yaml", text.Replace("title:", "crs: [EPSG:5254], title:", StringComparison.Ordinal));

        var ran = await _rig.RunAsync("plan", file);

        Assert.Equal((2, ""), (ran.Code, ran.Error));
        Assert.StartsWith("Compared with revision 1 (active).\n\n", ran.Text, StringComparison.Ordinal);
        Assert.Contains("\n\nClients lose:\n  layer \"slow\"\n\nWarnings:\n" + file + ":2:", ran.Text);
        Assert.Contains("\nlayers.places: No spatial index on ", ran.Text, StringComparison.Ordinal);
        Assert.EndsWith(
            "\nValid, 2 warnings. Nothing has changed yet.\nTables, columns and styles were checked. No map was drawn.\n"
                + $"To activate: mapvolt apply {file} --base 1\n",
            ran.Text,
            StringComparison.Ordinal
        );
    }

    /// <summary>The operator did nothing to the document, and still clients would lose a column with the next start.</summary>
    [Fact]
    public async Task The_same_document_tells_what_a_changed_table_takes_away()
    {
        const string View = "CREATE VIEW switch_tests_a.owned AS SELECT id, geom";
        await using var database = await SwitchDatabase.OpenAsync();
        await SwitchDatabase.RunAsync(database, $"{View}, 'x'::text AS owner FROM switch_tests_a.places");
        var text = $$"""
            version: 1
            sources: { city: { type: postgis, connection: "file:{{Connection(
                "a",
                TestDatabase.ConnectionString()
            )}}" } }
            layers: { owned: { source: city, table: switch_tests_a.owned, key: [id] } }
            """;
        _rig.Folder.WriteRevision(1, null, text);
        _rig.Folder.Write("active", "1\n");
        _rig.Folder.Write("mapvolt.yaml", text);
        await using var host = await _rig.ServeAsync();
        const string Same = "No change. The documents say the same; only comments or layout may differ.\n";
        const string Lost =
            "\nThe document is the same, but the tables have changed.\nClients lose:\n  column owner of owned (WFS)\n\n";

        var before = await _rig.AnswerAsync("plan", _rig.Folder.File("mapvolt.yaml"));
        await SwitchDatabase.RunAsync(database, $"DROP VIEW switch_tests_a.owned; {View} FROM switch_tests_a.places");
        var after = await _rig.AnswerAsync("plan", _rig.Folder.File("mapvolt.yaml"));

        Assert.StartsWith(Same, before, StringComparison.Ordinal);
        Assert.DoesNotContain("lients", before, StringComparison.Ordinal);
        Assert.StartsWith(Same + Lost, after, StringComparison.Ordinal);
        Assert.Contains(" Nothing to apply.\n", after, StringComparison.Ordinal);
    }

    /// <summary>
    /// Ctrl+C. The command has nothing to repair, so it says nothing, and the server is free for the next one. A shell
    /// that starts a job in the background lets it ignore this signal; then the other one that ends a program is sent.
    /// </summary>
    [Fact]
    public async Task A_command_that_is_stopped_frees_the_server()
    {
        var (host, file) = await ServeAsync();
        await using var _ = host;
        _proxy.Freeze();
        var plan = Start("plan", file);
        var end = AdminRig.EndAsync(plan);
        await LoopRig.UntilAsync(() => _proxy.Accepted > 0, "the plan asks the database");
        Assert.Equal(
            "mapvolt: Not compared: another plan, apply or rollback is running. Try again when it has ended. Nothing was "
                + "changed.\n",
            await _rig.FailsAsync("plan", file)
        );

        var isIgnored = (await _rig.RunAsync("/bin/sh", ["-c", "kill -INT $$; echo alive"])).Text != "";
        await _rig.RunAsync("/bin/kill", [isIgnored ? "-TERM" : "-INT", $"{plan.Id}"]);
        var ran = await end.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.NotEqual(0, ran.Code);
        Assert.Equal(("", ""), (ran.Text, ran.Error));
        // Free while the database is still silent: this document needs none.
        _rig.Folder.Write("wrong.yaml", "version: 2\n");
        var wrong = _rig.Folder.File("wrong.yaml");
        await UntilAsync(
            async () => (await _rig.FailsAsync("plan", wrong)).StartsWith("mapvolt: Not valid: 1 error. "),
            "the server takes the next plan"
        );
        _proxy.Thaw();
        Assert.Equal(2, (await _rig.RunAsync("plan", file)).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_server_that_ends_during_a_plan_is_named(bool isKilled)
    {
        var (host, file) = await ServeAsync();
        await using var _ = host;
        _proxy.Freeze();
        var plan = AdminRig.EndAsync(Start("plan", file));
        await LoopRig.UntilAsync(() => _proxy.Accepted > 0, "the plan asks the database");

        await (isKilled ? host.KillAsync() : host.StopAsync());

        var ran = await plan.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var text = isKilled
            ? AdminClientTests.Ended
            : "mapvolt: Not compared: the server is stopping. Run the command again when it has started. Nothing was changed.\n";
        Assert.Equal((1, "", text), (ran.Code, ran.Text, ran.Error));
        Assert.True(isKilled || host.ExitCode == 0);
    }

    /// <summary>The name of a database is hidden in what the database says, but a source with that name is still named.</summary>
    [Fact]
    public async Task A_source_with_the_name_of_its_database_is_named()
    {
        using var own = new StallingProxy(TestDatabase.ConnectionString());
        var database = new Npgsql.NpgsqlConnectionStringBuilder(own.ConnectionString).Database!;
        var text = Document('a', Connection("a", own.ConnectionString + $";SSL Password={Secret}"))
            .Replace("city_a", database, StringComparison.Ordinal);
        _rig.Folder.WriteRevision(1, null, text);
        _rig.Folder.Write("active", "1\n");
        _rig.Folder.Write("mapvolt.yaml", $"# {Secret}\n{text}");
        var file = _rig.Folder.File("mapvolt.yaml");
        await using var host = await _rig.ServeAsync();

        var held = await _rig.FailsAsync("plan", file);
        Assert.StartsWith(
            $"mapvolt: Not valid: line 1 of the document holds the password of source {database}. Stored ",
            held,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain(Secret, held, StringComparison.Ordinal);

        own.Dispose();
        _rig.Folder.Write("mapvolt.yaml", text.Replace("Schema a", "Another", StringComparison.Ordinal));
        var ran = await _rig.RunAsync("plan", file);
        Assert.Equal((2, ""), (ran.Code, ran.Error));
        Assert.Contains(
            $"\nNo map was drawn. The tables of source {database} were not checked, because it does not answer.\n",
            ran.Text,
            StringComparison.Ordinal
        );
    }
}
