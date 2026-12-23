using System.Globalization;
using System.Text.RegularExpressions;
using Mapvolt.Config;

namespace Mapvolt.Host;

/// <summary>What the user asked for on the command line, or in the environment.</summary>
/// <param name="Command">The command that runs.</param>
/// <param name="ConfigFile">The document, or null to start without layers.</param>
/// <param name="Listen">The address as <c>host:port</c>.</param>
/// <param name="KeyClient">The client of <c>key new</c>.</param>
/// <param name="Init">What <c>init</c> is asked to do.</param>
/// <param name="DataDirectory">The directory of revisions, as it was given.</param>
/// <param name="Revision">The number after <c>show</c> or <c>rollback</c>.</param>
/// <param name="IsDataDirectoryGiven">The option named the directory, so a command that is printed names it too.</param>
/// <param name="Document">The file of <c>plan</c> or <c>apply</c>, or <c>-</c> for standard input.</param>
/// <param name="Base">The number after <c>--base</c> of <c>apply</c>.</param>
internal sealed partial record CommandLine(
    CommandKind Command,
    string? ConfigFile,
    string Listen,
    string? KeyClient = null,
    InitOptions? Init = null,
    string DataDirectory = CommandLine.DefaultDataDirectory,
    bool IsDataDirectoryGiven = false,
    long? Revision = null,
    string? Document = null,
    long? Base = null
)
{
    /// <summary>A bare start listens on localhost only. The container image sets all addresses.</summary>
    public const string DefaultListen = "127.0.0.1:8080";

    public const string ListenVariable = "MAPVOLT_LISTEN";
    public const string ConfigVariable = "MAPVOLT_CONFIG";
    public const string DataDirectoryVariable = "MAPVOLT_DATA_DIR";
    public const string DefaultDataDirectory = "/var/lib/mapvolt";

    public const string Usage = """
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

    /// <summary>The arguments win over the environment, the environment over the defaults.</summary>
    /// <exception cref="ArgumentException">
    /// Wrong use, for example an unknown command or option, a missing value, or an address that is not <c>host:port</c>.
    /// No message repeats a value, because a password may have been typed in any place. Only the name of an unknown
    /// option is shown, and only if it has the form of a name.
    /// </exception>
    public static CommandLine Parse(string[] args, Func<string, string?> environment)
    {
        var kind = CommandKind.Serve;
        string? config = null;
        string? listen = null;
        string? data = null;
        var commandSeen = false;
        for (var i = 0; i < args.Length; i++)
        {
            var (name, inline) = Split(args[i]);
            switch (name)
            {
                case "--help" or "-h" or "-?":
                    return new CommandLine(CommandKind.Help, null, DefaultListen);
                case "--version":
                    return new CommandLine(CommandKind.Version, null, DefaultListen);
                case "--config":
                    config = Value(args, ref i, name, inline, "--config mapvolt.yaml");
                    break;
                case "--listen":
                    listen = Value(args, ref i, name, inline, "--listen 0.0.0.0:8080");
                    break;
                case "init" when !commandSeen && inline is null:
                    var foreign =
                        config is not null ? "--config"
                        : listen is not null ? "--listen"
                        : data is not null ? "--data-dir"
                        : null;
                    return InitOf(args[(i + 1)..], foreign);
                case "--data-dir":
                    const string Data = "--data-dir /var/lib/mapvolt";
                    data = NonEmpty(ValueOnce(args, ref i, name, inline, data, Data)) ?? throw NeedsValue(name, Data);
                    break;
                case "--base":
                    throw new ArgumentException(BaseIsOfApply);
                case "plan"
                or "apply"
                or "rollback"
                or "status"
                or "show"
                or "history" when !commandSeen && inline is null:
                    var ofServe =
                        config is not null ? "--config"
                        : listen is not null ? "--listen"
                        : null;
                    return ServerCommandOf(name, args[(i + 1)..], ofServe, data, environment);
                case "key" when !commandSeen && inline is null:
                    return new CommandLine(CommandKind.KeyNew, null, DefaultListen, KeyClientOf(args[(i + 1)..]));
                case "serve" or "health" when !commandSeen && inline is null:
                    kind = name == "serve" ? CommandKind.Serve : CommandKind.Health;
                    commandSeen = true;
                    break;
                default:
                    throw new ArgumentException(Unknown(name));
            }
        }

        config ??= NonEmpty(environment(ConfigVariable));
        var isFromOption = listen is not null;
        listen ??= NonEmpty(environment(ListenVariable)) ?? DefaultListen;
        CheckListen(listen, isFromOption);
        data ??= NonEmpty(environment(DataDirectoryVariable)) ?? DefaultDataDirectory;
        return new CommandLine(kind, config, listen, DataDirectory: data);
    }

    private const string BaseIsOfApply = "--base is an option of apply only.";

    /// <summary>
    /// A command for a running server. It takes the data directory, <c>plan</c> and <c>apply</c> a document,
    /// <c>rollback</c> and <c>show</c> a number. The variables of <c>serve</c> do not concern it.
    /// </summary>
    /// <param name="foreign">An option of serve that stood before the word.</param>
    private static CommandLine ServerCommandOf(
        string word,
        string[] rest,
        string? foreign,
        string? data,
        Func<string, string?> environment
    )
    {
        if (rest.Any(a => a is "--help" or "-h" or "-?"))
        {
            return new CommandLine(CommandKind.Help, null, DefaultListen);
        }
        if (foreign is not null)
        {
            throw NotOfServerCommand(word, foreign);
        }

        long? revision = null;
        long? baseNumber = null;
        string? document = null;
        for (var i = 0; i < rest.Length; i++)
        {
            var (name, inline) = Split(rest[i]);
            switch (name)
            {
                case "--data-dir":
                    const string Data = "--data-dir /var/lib/mapvolt";
                    data = NonEmpty(ValueOnce(rest, ref i, name, inline, data, Data)) ?? throw NeedsValue(name, Data);
                    break;
                case "--config" or "--listen":
                    throw NotOfServerCommand(word, name);
                case "--base" when word == "apply":
                    baseNumber = BaseOf(rest, ref i, inline, baseNumber);
                    break;
                case "--base":
                    throw new ArgumentException(BaseIsOfApply);
                case "--no-wait" when word == "apply":
                    throw new ArgumentException(
                        "--no-wait is not built yet. Leave it out: apply waits until the revision is active."
                    );
                default:
                    if (word is "plan" or "apply")
                    {
                        document =
                            document is null && (name == "-" || !name.StartsWith('-'))
                                ? rest[i]
                                : throw new ArgumentException(Takes(word));
                    }
                    else if (word == "show")
                    {
                        revision = (revision is null ? NumberOf(rest[i]) : null)
                            ?? throw new ArgumentException(
                                $"show takes the number of one revision, for example {new ProgramName().Of("show 41")}. List them with {new ProgramName().Of("history")}."
                            );
                    }
                    else if (
                        word == "rollback"
                        && revision is null
                        && (!rest[i].StartsWith('-') || long.TryParse(rest[i], CultureInfo.InvariantCulture, out _)) // -1 is a number, not an option
                    )
                    {
                        revision = NumberOf(rest[i]) ?? throw RollbackNeedsNumber();
                    }
                    else
                    {
                        throw new ArgumentException(Takes(word));
                    }
                    break;
            }
        }

        if (word is "plan" or "apply" && NonEmpty(document) is null)
        {
            throw new ArgumentException(
                $"{word} needs a document, for example {new ProgramName().Of($"{word} mapvolt.yaml")}. Write - to read standard input."
            );
        }
        if (word == "rollback" && revision is null)
        {
            throw RollbackNeedsNumber();
        }
        var given = data is not null;
        data ??= NonEmpty(environment(DataDirectoryVariable)) ?? DefaultDataDirectory;
        var kind = word switch
        {
            "plan" => CommandKind.Plan,
            "apply" => CommandKind.Apply,
            "rollback" => CommandKind.Rollback,
            "status" => CommandKind.Status,
            "show" => CommandKind.Show,
            _ => CommandKind.History,
        };
        return new CommandLine(kind, null, DefaultListen, DataDirectory: data)
        {
            IsDataDirectoryGiven = given,
            Revision = revision,
            Document = document,
            Base = baseNumber,
        };
    }

    private static long? NumberOf(string? text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number
            : null;

    private static long BaseOf(string[] rest, ref int i, string? inline, long? before)
    {
        if (before is not null)
        {
            throw new ArgumentException(
                "--base is given more than once. apply compares with one revision: remove all but one."
            );
        }
        var value = inline ?? (i + 1 < rest.Length && !rest[i + 1].StartsWith('-') ? rest[++i] : null);
        if (value == "damaged")
        {
            var program = new ProgramName();
            throw new ArgumentException(
                $"--base takes a number. If the file 'active' is damaged or missing, run {program.Of("history")}, then {program.Of("rollback N")}."
            );
        }
        return NumberOf(value)
            ?? throw new ArgumentException(
                $"--base takes the number of a revision, as {new ProgramName().Of("plan")} prints it."
            );
    }

    private static ArgumentException RollbackNeedsNumber() =>
        new(
            $"rollback needs the number of a revision, for example {new ProgramName().Of("rollback 41")}. List them with {new ProgramName().Of("history")}."
        );

    private static ArgumentException NotOfServerCommand(string word, string option)
    {
        return new ArgumentException(
            option == "--config"
                ? $"--config is an option of serve. {Takes(word)} A server started with --config takes no commands."
                : $"--listen is an option of serve and health. {Takes(word)}"
        );
    }

    private static string Takes(string word) =>
        word switch
        {
            "plan" => "plan takes one document and --data-dir only.",
            "apply" => "apply takes one document, --base and --data-dir only.",
            "rollback" => "rollback takes the number of one revision and --data-dir only.",
            "show" => "show takes --data-dir and the number of one revision.",
            _ => $"{word} takes --data-dir only.",
        };

    /// <summary>An option is named only if it has the form of a name of an option.</summary>
    private static string Unknown(string name) =>
        name is "--source" or "--schema" or "--output"
            ? $"{name} is an option of init. Write it after the word: mapvolt init --source <env:NAME | file:/path> [--schema <name>] [--output <file>]"
        : !name.StartsWith('-') ? "This command is not known. Run mapvolt --help to see the commands."
        : OptionName().IsMatch(name) ? $"The option '{name}' is not known. Run mapvolt --help to see the options."
        : "This option is not known. It is not shown, because it may hold a password. Run mapvolt --help to see the options.";

    [GeneratedRegex(@"^--[a-z]+(-[a-z]+)*\z")]
    private static partial Regex OptionName();

    /// <summary>The arguments after <c>init</c>. The variables of <c>serve</c> do not concern it.</summary>
    /// <param name="foreign">An option of another command that stood before <c>init</c>.</param>
    private static CommandLine InitOf(string[] rest, string? foreign)
    {
        if (rest.Any(a => a is "--help" or "-h" or "-?"))
        {
            return new CommandLine(CommandKind.Help, null, DefaultListen);
        }
        if (foreign is not null)
        {
            throw NotOfInit(foreign);
        }

        string? source = null;
        string? schema = null;
        string? output = null;
        string? last = null; // the option whose value stands directly before the next argument
        for (var i = 0; i < rest.Length; i++)
        {
            var (name, inline) = Split(rest[i]);
            switch (name)
            {
                case "--source":
                    source = ValueOnce(rest, ref i, name, inline, source, "--source env:CITY_DB");
                    break;
                case "--schema":
                    const string Schema = "--schema osm";
                    schema = NonEmpty(ValueOnce(rest, ref i, name, inline, schema, Schema))
                        ?? throw NeedsValue(name, Schema);
                    break;
                case "--output":
                    const string Output = "--output mapvolt.yaml";
                    output = NonEmpty(ValueOnce(rest, ref i, name, inline, output, Output))
                        ?? throw NeedsValue(name, Output);
                    if (output == "-")
                    {
                        throw new ArgumentException(
                            "--output does not take -. Leave --output out: the draft then goes to standard output."
                        );
                    }
                    break;
                case "--config" or "--listen" or "--data-dir":
                    throw NotOfInit(name);
                default:
                    throw new ArgumentException(NotKnown(rest[i], i + 1, source, output, last));
            }
            last = name;
        }

        if (source is null)
        {
            throw new ArgumentException(
                "init needs --source, for example --source env:CITY_DB. Set the variable first, with the quotes: export CITY_DB=\"Host=...;Port=5432;Database=...;Username=...;Password=...\""
            );
        }
        if (source.StartsWith("env:", StringComparison.Ordinal) && source.Length > "env:".Length + 1024)
        {
            throw new ArgumentException(
                "The name of the variable in --source is longer than 1,024 characters. Use a shorter name."
            );
        }
        return Draft.IsReference(source)
            ? new CommandLine(CommandKind.Init, null, DefaultListen, Init: new(source, schema, output))
            : throw new ArgumentException(
                "--source is not a reference. The value is not shown, because it may hold a password. Write env:NAME to read the connection from the variable NAME, or file:/path to read it from a file. If you typed a password, remove it from the history of your shell and change the password."
            );
    }

    /// <summary>
    /// The value of an option that is given once. A next argument that starts with a hyphen is another option, so the
    /// value was forgotten.
    /// </summary>
    private static string ValueOnce(
        string[] rest,
        ref int i,
        string name,
        string? inline,
        string? before,
        string example
    )
    {
        if (before is not null)
        {
            throw new ArgumentException(
                name switch
                {
                    "--schema" =>
                        "--schema is given more than once. init reads one schema, or all of them without --schema. Give it once, or leave it out.",
                    "--data-dir" =>
                        "--data-dir is given more than once. A command takes one data directory: remove all but one.",
                    _ => $"{name} is given more than once. init takes it once: remove all but one.",
                }
            );
        }

        // A lone hyphen after --output has a text of its own.
        var isForgotten =
            inline is null
            && i + 1 < rest.Length
            && rest[i + 1].StartsWith('-')
            && (name, rest[i + 1]) is not ("--output", "-");
        return isForgotten ? throw NeedsValue(name, example) : Value(rest, ref i, name, inline, example);
    }

    /// <summary>
    /// The refusal of an argument that <c>init</c> does not know: the first rule that fits counts. The argument is never
    /// shown, only the name of an option in the safe form.
    /// </summary>
    /// <param name="n">Its place after the word <c>init</c>, from 1.</param>
    private static string NotKnown(string argument, int n, string? source, string? output, string? last)
    {
        var (name, _) = Split(argument);
        var isWord = !argument.StartsWith('-');
        var at = $"Argument {n} after init";
        return argument switch
        {
            _ when OptionName().IsMatch(name) =>
                $"The option '{name}' is not known. init takes --source, --schema and --output.",
            "-o" => $"{at} is not known. To write the draft to a file, use --output <file>.",
            _ when isWord && output is null && (Ends(".yaml") || Ends(".yml")) =>
                $"{at} stands without an option. If it is the file for the draft, put --output in front of it.",
            _ when isWord && source is null && (Starts("env:") || Starts("file:")) =>
                $"{at} stands without an option. If it says where the connection is, put --source in front of it.",
            _ when isWord && last == "--schema" =>
                $"{at} is one too many. --schema takes one name. Without --schema, init reads all schemas.",
            _ when isWord && last == "--output" =>
                $"{at} is one too many. --output takes one file. Put a path with spaces in quotes.",
            _ =>
                $"{at} is not known. It is not shown, because it may hold a password. init takes --source, --schema and --output, each with a value.",
        };

        bool Starts(string start) => argument.StartsWith(start, StringComparison.Ordinal);
        bool Ends(string end) => argument.EndsWith(end, StringComparison.Ordinal);
    }

    private static ArgumentException NotOfInit(string option) =>
        new(
            option == "--config"
                ? "--config is not an option of init. To write the draft to a file, use --output <file>."
                : $"The option '{option}' does not belong to init. Remove it. Run mapvolt --help to see the options."
        );

    /// <summary>
    /// The one name after <c>key new</c>. A refusal quotes the rule and never the name: a key may have been pasted in its
    /// place, and the log of a terminal is kept.
    /// </summary>
    private static string KeyClientOf(string[] rest)
    {
        const string Use = "Use: mapvolt key new <client>.";
        if (rest is not ["new", var client])
        {
            throw new ArgumentException($"The command 'key' takes new and one client name. {Use}");
        }
        if (client.StartsWith(AccessKey.Prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"A client name must not start like an access key, in any letter case. {Use}");
        }
        if (client.Equals("public", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"The name public, in any letter case, stands for everybody and is not a client. {Use}"
            );
        }
        return KeyLines.IsClientName(client)
            ? client
            : throw new ArgumentException(
                $"A client name is [A-Za-z_][A-Za-z0-9_-]* and at most {KeyLines.ClientLength} characters: "
                    + $"it starts with a letter or an underscore. {Use}"
            );
    }

    /// <summary>The URL for Kestrel. The address was checked by <see cref="Parse"/>.</summary>
    public string ListenUrl
    {
        get
        {
            var colon = Listen.LastIndexOf(':');
            return $"http://{Listen[..colon]}:{Listen[(colon + 1)..]}";
        }
    }

    private static (string Name, string? Inline) Split(string argument)
    {
        var equals = argument.StartsWith("--", StringComparison.Ordinal)
            ? argument.IndexOf('=', StringComparison.Ordinal)
            : -1;
        return equals < 0 ? (argument, null) : (argument[..equals], argument[(equals + 1)..]);
    }

    private static string Value(string[] args, ref int i, string name, string? inline, string example)
    {
        if (inline is not null)
        {
            return inline;
        }
        return i + 1 < args.Length ? args[++i] : throw NeedsValue(name, example);
    }

    private static ArgumentException NeedsValue(string name, string example) =>
        new($"{name} needs a value, for example {example}. Add the value after {name}.");

    private static string? NonEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    private static void CheckListen(string listen, bool isFromOption)
    {
        var colon = listen.LastIndexOf(':');
        var host = colon > 0 ? listen[..colon] : "";
        var portText = colon >= 0 ? listen[(colon + 1)..] : "";
        var portOk =
            int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            && port is >= 0 and <= 65535;
        var hostOk = host.Length > 0 && !host.Any(c => char.IsWhiteSpace(c) || c == '/');
        if (!portOk || !hostOk)
        {
            var (from, option) = isFromOption ? ("--listen", "--listen ") : (ListenVariable, "");
            throw new ArgumentException(
                $"The value of {from} is not host:port with a port from 0 to 65535. It is not shown, because it may hold a password. Write it without http://, for example {option}127.0.0.1:8080 or {option}0.0.0.0:8080."
            );
        }
    }
}

internal enum CommandKind
{
    Serve,
    Health,
    Help,
    Version,
    KeyNew,
    Init,
    Plan,
    Apply,
    Rollback,
    Status,
    Show,
    History,
}
