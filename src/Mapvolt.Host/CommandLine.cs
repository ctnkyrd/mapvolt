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
internal sealed partial record CommandLine(
    CommandKind Command,
    string? ConfigFile,
    string Listen,
    string? KeyClient = null,
    InitOptions? Init = null
)
{
    /// <summary>A bare start listens on localhost only. The container image sets all addresses.</summary>
    public const string DefaultListen = "127.0.0.1:8080";

    public const string ListenVariable = "MAPVOLT_LISTEN";
    public const string ConfigVariable = "MAPVOLT_CONFIG";

    public const string Usage = """
        Usage: mapvolt [serve] [--config <file>] [--listen <host:port>]
               mapvolt init --source <env:NAME | file:/path> [--schema <name>] [--output <file>]
               mapvolt health [--listen <host:port>]
               mapvolt key new <client>
               mapvolt --help | --version

        Commands:
          serve     Starts the server. This is the default command.
          init      Reads a PostGIS database and writes a draft of the configuration document. It only sends reads.
                    Use a database user that can only read what may be public. A superuser is refused.
          health    Asks a running server on this machine whether it answers; exit code 0 or 1.
          key new   Prints a new access key for a client, once, and the line for the file of keys. It writes nothing.
                    Run it with docker exec, not docker run, so that the key is not in the log of the container.

        Options:
          --config <file>     The configuration document. Also MAPVOLT_CONFIG. Without it the server has no layers.
          --listen <host:port> The address to listen on. Also MAPVOLT_LISTEN. Default 127.0.0.1:8080.
          --source <ref>      For init: where the connection is. env:NAME reads a variable, file:/path reads a file.
          --schema <name>     For init: reads this schema only. Without it, all schemas.
          --output <file>     For init: writes the draft to a new file that only you can read, never over one.
                              Without it, to standard output.
          --help              Shows this text.
          --version           Shows the version.

        Exit codes: 0 done. 1 failed: serve cannot run, health got no answer, or init wrote nothing.
                    2 init wrote a draft with no layers. 64 wrong use.
        """;

    /// <summary>The arguments win over the environment, the environment over the defaults.</summary>
    /// <exception cref="ArgumentException">
    /// Unknown command or option, a missing value, or an address that is not <c>host:port</c>. No message repeats a value,
    /// because a password may have been typed in any place.
    /// </exception>
    public static CommandLine Parse(string[] args, Func<string, string?> environment)
    {
        var kind = CommandKind.Serve;
        string? config = null;
        string? listen = null;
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
                        : null;
                    return InitOf(args[(i + 1)..], foreign);
                // Only init has a text for it, as long as no command has this option.
                case "--data-dir" when Array.IndexOf(args, "init", i + 1) is var at and >= 0:
                    return InitOf(args[(at + 1)..], name);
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
        listen ??= NonEmpty(environment(ListenVariable)) ?? DefaultListen;
        CheckListen(listen);
        return new CommandLine(kind, config, listen);
    }

    /// <summary>An option is named only if it has the form of a name of an option.</summary>
    private static string Unknown(string name) =>
        !name.StartsWith('-') ? "This command is not known. Run mapvolt --help to see the commands."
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
        for (var i = 0; i < rest.Length; i++)
        {
            var (name, inline) = Split(rest[i]);
            switch (name)
            {
                case "--source":
                    source = Value(rest, ref i, name, inline, "--source env:CITY_DB");
                    break;
                case "--schema":
                    const string Schema = "--schema osm";
                    schema = NonEmpty(Value(rest, ref i, name, inline, Schema)) ?? throw NeedsValue(name, Schema);
                    break;
                case "--output":
                    const string Output = "--output mapvolt.yaml";
                    output = NonEmpty(Value(rest, ref i, name, inline, Output)) ?? throw NeedsValue(name, Output);
                    break;
                case "--config" or "--listen" or "--data-dir":
                    throw NotOfInit(name);
                default:
                    throw new ArgumentException(
                        "init does not know one of its arguments. It is not shown, because it may hold a password. Write --source env:NAME, and run mapvolt --help to see the options."
                    );
            }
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

    private static void CheckListen(string listen)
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
            throw new ArgumentException(
                $"The listen address '{listen}' is not host:port with a port from 0 to 65535, "
                    + $"for example 127.0.0.1:8080 or 0.0.0.0:8080. Change --listen or {ListenVariable}."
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
}
