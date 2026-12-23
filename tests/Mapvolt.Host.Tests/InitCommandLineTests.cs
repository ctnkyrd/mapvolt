namespace Mapvolt.Host.Tests;

/// <summary>
/// The arguments of <c>mapvolt init</c>. Whoever forgets that <c>--source</c> takes a reference types the connection
/// itself, so a refusal never repeats an argument: each text below is the whole output.
/// </summary>
[Trait("Package", "Draft")]
public sealed class InitCommandLineTests
{
    private const string NoSource =
        "init needs --source, for example --source env:CITY_DB. Set the variable first, with the quotes: export "
        + "CITY_DB=\"Host=...;Port=5432;Database=...;Username=...;Password=...\"";
    private const string NoReference =
        "--source is not a reference. The value is not shown, because it may hold a password. Write env:NAME to read the "
        + "connection from the variable NAME, or file:/path to read it from a file. If you typed a password, remove it "
        + "from the history of your shell and change the password.";
    private const string LongName =
        "The name of the variable in --source is longer than 1,024 characters. Use a shorter name.";
    private const string Config =
        "--config is not an option of init. To write the draft to a file, use --output <file>.";
    private const string Listen =
        "The option '--listen' does not belong to init. Remove it. Run mapvolt --help to see the options.";
    private const string DataDir =
        "The option '--data-dir' does not belong to init. Remove it. Run mapvolt --help to see the options.";
    private const string Unknown =
        "Argument {n} after init is not known. It is not shown, because it may hold a password. init takes --source, "
        + "--schema and --output, each with a value.";
    private const string ShortOutput =
        "Argument {n} after init is not known. To write the draft to a file, use --output <file>.";
    private const string FileAlone =
        "Argument {n} after init stands without an option. If it is the file for the draft, put --output in front of it.";
    private const string SourceAlone =
        "Argument {n} after init stands without an option. If it says where the connection is, put --source in front of it.";
    private const string SecondSchema =
        "Argument {n} after init is one too many. --schema takes one name. Without --schema, init reads all schemas.";
    private const string SecondFile =
        "Argument {n} after init is one too many. --output takes one file. Put a path with spaces in quotes.";
    private const string SourceValue =
        "--source needs a value, for example --source env:CITY_DB. Add the value after --source.";
    private const string SchemaValue =
        "--schema needs a value, for example --schema osm. Add the value after --schema.";
    private const string OutputValue =
        "--output needs a value, for example --output mapvolt.yaml. Add the value after --output.";
    private const string SourceTwice = "--source is given more than once. init takes it once: remove all but one.";
    private const string OutputTwice = "--output is given more than once. init takes it once: remove all but one.";
    private const string SchemaTwice =
        "--schema is given more than once. init reads one schema, or all of them without --schema. Give it once, or "
        + "leave it out.";
    private const string NoHyphen =
        "--output does not take -. Leave --output out: the draft then goes to standard output.";
    private const string NoCommand = "This command is not known. Run mapvolt --help to see the commands.";

    private const string HiddenOption =
        "This option is not known. It is not shown, because it may hold a password. Run mapvolt --help to see the options.";

    private const string Help = """
        Usage: mapvolt [serve] [--config <file>] [--data-dir <folder>] [--listen <host:port>]
               mapvolt init --source <env:NAME | file:/path> [--schema <name>] [--output <file>]
               mapvolt plan <file | -> [--data-dir <folder>]
               mapvolt apply <file | -> [--base <number>] [--data-dir <folder>]
               mapvolt rollback <number> [--data-dir <folder>]
               mapvolt history | status [--data-dir <folder>]
               mapvolt show [<number>] [--data-dir <folder>]
               mapvolt health [--listen <host:port>]
               mapvolt key new <client>
               mapvolt --help | --version

        Commands:
          serve     Starts the server. This is the default command.
          init      Reads a PostGIS database and writes a draft of the configuration document. It only sends reads.
                    Use a database user that can only read what may be public. A superuser is refused.
          plan      Shows what a document would change and what clients lose. Changes nothing, draws no map.
          apply     Makes a document the active revision, without a restart. - reads standard input.
          rollback  Makes the content of an earlier revision active, as a new revision.
                    To see first what it changes: mapvolt show 40 | mapvolt plan -
          history   Lists the stored revisions.
          show      Prints a stored document, without a number the active one. Write it to a new file:
                    the shell empties an existing one before the command runs.
          status    Shows the active revision, the sources and the layers.
          health    Asks a running server on this machine whether it answers; exit code 0 or 1.
          key new   Prints a new access key for a client, once, and the line for the file of keys. It writes nothing.
                    Run it with docker exec, not docker run, so that the key is not in the log of the container.

        Options:
          --config <file>     The configuration document. Also MAPVOLT_CONFIG. Without it the server uses the active revision of --data-dir.
          --data-dir <folder>  The data directory of the server. Also MAPVOLT_DATA_DIR. Default /var/lib/mapvolt. With --config it must hold no revisions.
          --listen <host:port> The address to listen on. Also MAPVOLT_LISTEN. Default 127.0.0.1:8080.
          --base <number>      For apply: the revision that plan compared with. Needed once one is active.
          --source <ref>      For init: where the connection is. env:NAME reads a variable, file:/path reads a file.
          --schema <name>     For init: reads this schema only. Without it, all schemas.
          --output <file>     For init: writes the draft to a new file that only you can read, never over one.
                              Without it, to standard output.
          --help              Shows this text.
          --version           Shows the version.

        Exit codes: 0 done. 1 failed: the message says why.
                    2 plan: the change is valid, with warnings; init: a draft with no layers.
                    64 wrong use.
        """;

    private static async Task<(int Code, string Output, string Error)> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        return (await Cli.RunAsync(args, output, error), output.ToString(), error.ToString());
    }

    private static async Task RefusesAsync(string text, params string[] args) =>
        Assert.Equal((64, "", $"mapvolt: {text}\n"), await RunAsync(args));

    /// <summary>The arguments stand between bars, because a connection holds spaces and semicolons.</summary>
    [Theory]
    [InlineData(NoSource, "init")]
    [InlineData(NoSource, "init|--schema|osm")]
    [InlineData(NoSource, "init|--output=a.yaml")]
    [InlineData(Config, "init|--config|hunter2")]
    [InlineData(Config, "init|--source|env:A|--config=hunter2")]
    [InlineData(Config, "init|--source|env:A|--config")]
    [InlineData(Config, "--config|hunter2|init|--source|env:A")]
    [InlineData(Config, "--config=hunter2|init")]
    [InlineData(Listen, "init|--listen|hunter2")]
    [InlineData(Listen, "init|--source|env:A|--listen=hunter2")]
    [InlineData(Listen, "--listen|hunter2|init|--source|env:A")]
    [InlineData(DataDir, "init|--source|env:A|--data-dir|hunter2")]
    [InlineData(DataDir, "init|--data-dir=hunter2")]
    [InlineData(DataDir, "--data-dir|hunter2|init|--source|env:A")]
    [InlineData(DataDir, "--data-dir=hunter2|init")]
    [InlineData(SourceValue, "init|--source")]
    [InlineData(SchemaValue, "init|--source|env:A|--schema")]
    [InlineData(OutputValue, "init|--source|env:A|--output")]
    [InlineData(SchemaValue, "init|--source|env:A|--schema|")]
    [InlineData(SchemaValue, "init|--schema=|--source|env:A")]
    [InlineData(OutputValue, "init|--source|env:A|--output|")]
    [InlineData(OutputValue, "init|--output=|--source|env:A")]
    [InlineData(SourceValue, "init|--source|--schema|osm")]
    [InlineData(SourceValue, "init|--source|-Password=hunter2")]
    [InlineData(SourceValue, "init|--source|-")]
    [InlineData(NoReference, "init|--source=-hunter2")]
    [InlineData(SchemaValue, "init|--source|env:A|--schema|--output|a.yaml")]
    [InlineData(SchemaValue, "init|--source|env:A|--schema|-hunter2")]
    [InlineData(SchemaValue, "init|--source|env:A|--schema|-")]
    [InlineData(OutputValue, "init|--source|env:A|--output|--schema|osm")]
    [InlineData(OutputValue, "init|--source|env:A|--output|-hunter2")]
    [InlineData(OutputValue, "init|--source|env:A|--output|--")]
    [InlineData(NoHyphen, "init|--source|env:A|--output|-")]
    [InlineData(NoHyphen, "init|--source|env:A|--output=-")]
    [InlineData(SourceTwice, "init|--source|env:A|--source|env:B")]
    [InlineData(SourceTwice, "init|--source=env:A|--schema|osm|--source=env:A")]
    [InlineData(SourceTwice, "init|--source|env:A|--source=hunter2")]
    [InlineData(SourceTwice, "init|--source=env:A|--source|hunter2")]
    [InlineData(SourceTwice, "init|--source|env:A|--source")]
    [InlineData(SchemaTwice, "init|--source|env:A|--schema|osm|--schema|hunter2")]
    [InlineData(SchemaTwice, "init|--source|env:A|--schema=osm|--schema=osm")]
    [InlineData(SchemaTwice, "init|--source|env:A|--schema|osm|--schema=hunter2")]
    [InlineData(SchemaTwice, "init|--source|env:A|--schema=osm|--schema|--output")]
    [InlineData(OutputTwice, "init|--source|env:A|--output|a.yaml|--output|hunter2")]
    [InlineData(OutputTwice, "init|--source|env:A|--output=a.yaml|--output=a.yaml")]
    [InlineData(OutputTwice, "init|--source|env:A|--output|a.yaml|--output=")]
    [InlineData(OutputTwice, "init|--source|env:A|--output=a.yaml|--output|-")]
    [InlineData(NoCommand, "hunter2")]
    [InlineData(NoCommand, "Host=db;Password=hunter2")]
    [InlineData(NoCommand, "Init|--source|env:A")]
    public Task A_wrong_use_says_what_to_write_and_repeats_nothing(string text, string args) =>
        RefusesAsync(text, args.Split('|'));

    /// <summary>The position tells which one it is. The first rule that fits is taken.</summary>
    [Theory]
    [InlineData(1, ShortOutput, "init|-o|hunter2.yaml")]
    [InlineData(3, ShortOutput, "init|--source|env:A|-o")]
    [InlineData(1, FileAlone, "init|hunter2.yaml")]
    [InlineData(3, FileAlone, "init|--source|env:A|hunter2.yml")]
    [InlineData(4, FileAlone, "init|--source=env:A|--schema|osm|hunter2.yaml")]
    [InlineData(1, FileAlone, "init|file:/hunter2.yaml")]
    [InlineData(1, SourceAlone, "init|env:HUNTER2")]
    [InlineData(2, SourceAlone, "init|--schema=osm|env:HUNTER2")]
    [InlineData(3, SourceAlone, "init|--output|a.yaml|file:/hunter2.yaml")]
    [InlineData(5, SecondSchema, "init|--source|env:A|--schema|osm|hunter2")]
    [InlineData(3, SecondSchema, "init|--source=env:A|--schema=osm|env:HUNTER2")]
    [InlineData(6, SecondSchema, "init|--output|a.yaml|--source=env:A|--schema|osm|hunter2.yaml")]
    [InlineData(3, SecondSchema, "init|--schema|osm|")]
    [InlineData(5, SecondFile, "init|--source|env:A|--output|my|hunter2.yaml")]
    [InlineData(2, SecondFile, "init|--output=my|hunter2")]
    [InlineData(1, Unknown, "init|hunter2")]
    [InlineData(1, Unknown, "init|Host=db;Password=hunter2")]
    [InlineData(1, Unknown, "init|-Password=hunter2")]
    [InlineData(1, Unknown, "init|--Password=hunter2")]
    [InlineData(1, Unknown, "init|--hunter2")]
    [InlineData(1, Unknown, "init|--password\n")]
    [InlineData(1, Unknown, "init|-ohunter2.yaml")]
    [InlineData(1, Unknown, "init|--SOURCE|env:A")]
    [InlineData(1, Unknown, "init|serve")]
    [InlineData(1, Unknown, "init|init")]
    [InlineData(3, Unknown, "init|--source|env:A|hunter2")]
    [InlineData(3, Unknown, "init|--source|env:A|")]
    [InlineData(3, Unknown, "init|--source|env:A|env:HUNTER2")]
    [InlineData(5, Unknown, "init|--schema|osm|--source|env:A|hunter2")] // not directly after the schema
    [InlineData(5, Unknown, "init|--output|a.yaml|--source|env:A|hunter2.yaml")]
    public Task An_argument_that_init_does_not_know_is_told_by_its_position(int position, string text, string args) =>
        RefusesAsync(text.Replace("{n}", $"{position}", StringComparison.Ordinal), args.Split('|'));

    [Theory]
    [InlineData("--schemas", "init|--source|env:A|--schemas|hunter2")]
    [InlineData("--password", "init|--password=hunter2")]
    [InlineData("--dry-run", "init|--schema|osm|--dry-run")]
    [InlineData("--version", "init|--source|env:A|--version")]
    public Task An_unknown_option_of_init_is_named_without_its_value(string option, string args) =>
        RefusesAsync(
            $"The option '{option}' is not known. init takes --source, --schema and --output.",
            args.Split('|')
        );

    /// <summary>In front of <c>init</c>, or where the word was forgotten.</summary>
    [Theory]
    [InlineData("--source", "--source|env:HUNTER2|init")]
    [InlineData("--source", "--source=hunter2")]
    [InlineData("--source", "--source")]
    [InlineData("--schema", "--schema|hunter2|init|--source|env:A")]
    [InlineData("--schema", "serve|--schema=hunter2")]
    [InlineData("--output", "--output=hunter2|init|--source|env:A")]
    [InlineData("--output", "health|--output|hunter2")]
    public Task An_option_of_init_belongs_after_the_word(string option, string args) =>
        RefusesAsync(
            $"{option} is an option of init. Write it after the word: mapvolt init --source <env:NAME | file:/path> "
                + "[--schema <name>] [--output <file>]",
            args.Split('|')
        );

    /// <summary>A forgotten value would take the next option as its own. With the equals sign nothing is forgotten.</summary>
    [Fact]
    public void A_value_that_starts_with_a_hyphen_is_written_with_an_equals_sign()
    {
        string[] args = ["init", "--source", "env:A", "--schema=-s", "--output=-x"];

        Assert.Equal(new InitOptions("env:A", "-s", "-x"), CommandLine.Parse(args, _ => null).Init);
        args[^1] = "--output=./-";
        Assert.Equal("./-", CommandLine.Parse(args, _ => null).Init!.Output);
    }

    /// <summary>Without <c>init</c>. The name is shown only if it looks like one of ours, and never what follows it.</summary>
    [Theory]
    [InlineData("--frobnicate", "--frobnicate")]
    [InlineData("--password", "--password=hunter2")]
    [InlineData("--password", "--password|hunter2")]
    [InlineData("--password", "--password=hunter2\nmapvolt: b")]
    [InlineData("--max-old-space", "serve|--max-old-space=Password=hunter2")]
    [InlineData(null, "-Password=hunter2")]
    [InlineData(null, "-password")]
    [InlineData(null, "serve|-Phunter2")]
    [InlineData(null, "--Password=hunter2")]
    [InlineData(null, "--passworD")]
    [InlineData(null, "--hunter2")]
    [InlineData(null, "--hunter2=x")]
    [InlineData(null, "--pass_word=x")]
    [InlineData(null, "--pass.word=x")]
    [InlineData(null, "--pass--word=x")]
    [InlineData(null, "--password-=x")]
    [InlineData(null, "---password=x")]
    [InlineData(null, "--parolası=x")]
    [InlineData(null, "--password\n")] // a dollar sign in a pattern accepts this one
    [InlineData(null, "--pass\nmapvolt: b=x")]
    [InlineData(null, "--pass\u200bword=x")]
    [InlineData(null, "--=hunter2")]
    [InlineData(null, "--")]
    [InlineData(null, "-")]
    public Task An_unknown_option_is_shown_only_if_it_can_hold_no_value(string? shown, string args) =>
        RefusesAsync(
            shown is null ? HiddenOption : $"The option '{shown}' is not known. Run mapvolt --help to see the options.",
            args.Split('|')
        );

    [Theory]
    [InlineData("Host=db;Username=u;Password=hunter2")]
    [InlineData("postgresql://u:hunter2@db/city")]
    [InlineData("hunter2")]
    [InlineData("")]
    [InlineData("env:")]
    [InlineData("env:MY-DB")]
    [InlineData("env:Host=db;Password=hunter2")]
    [InlineData("ENV:CITY_DB")]
    [InlineData("file:relative")]
    [InlineData("file:/a\nmapvolt: b")]
    [InlineData("env:{key}")]
    public async Task A_source_that_is_no_reference_is_refused_and_not_shown(string value)
    {
        value = value.Replace("{key}", "mvk1_" + new string('a', 43), StringComparison.Ordinal);

        await RefusesAsync(NoReference, "init", "--source", value);
        await RefusesAsync(NoReference, "init", "--schema", "osm", "--source=" + value);
    }

    [Fact]
    public async Task The_name_of_a_variable_has_at_most_1024_characters()
    {
        var longest = new string('A', 1024);

        await RefusesAsync(LongName, "init", "--source", $"env:{longest}A");
        await RefusesAsync(LongName, "init", "--source", $"env:Password={longest}");
        Assert.Equal(1, (await RunAsync("init", "--source", $"env:{longest}")).Code); // it has no value
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("init", "--help")]
    [InlineData("init", "-h")]
    [InlineData("init", "-?")]
    [InlineData("init", "--source", "hunter2", "--nonsense", "--help")]
    [InlineData("init", "--source", "--help")]
    [InlineData("init", "--output", "-", "--output", "-", "--help")]
    [InlineData("--config", "a.yaml", "init", "-h")]
    public async Task The_help_comes_before_every_complaint(params string[] args) =>
        Assert.Equal((0, Help + "\n", ""), await RunAsync(args));
}
