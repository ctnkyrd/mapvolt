using System.Globalization;

namespace Mapvolt.Host;

/// <summary>What the user asked for on the command line, or in the environment.</summary>
/// <param name="Command">The command that runs.</param>
/// <param name="ConfigFile">The document, or null to start without layers.</param>
/// <param name="Listen">The address as <c>host:port</c>.</param>
internal sealed record CommandLine(CommandKind Command, string? ConfigFile, string Listen)
{
    /// <summary>A bare start listens on localhost only. The container image sets all addresses.</summary>
    public const string DefaultListen = "127.0.0.1:8080";

    public const string ListenVariable = "MAPVOLT_LISTEN";
    public const string ConfigVariable = "MAPVOLT_CONFIG";

    public const string Usage = """
        Usage: mapvolt [serve] [--config <file>] [--listen <host:port>]
               mapvolt health [--listen <host:port>]
               mapvolt --help | --version

        Commands:
          serve     Starts the server. This is the default command.
          health    Asks a running server on this machine whether it answers; exit code 0 or 1.

        Options:
          --config <file>     The configuration document. Also MAPVOLT_CONFIG. Without it the server has no layers.
          --listen <host:port> The address to listen on. Also MAPVOLT_LISTEN. Default 127.0.0.1:8080.
          --help              Shows this text.
          --version           Shows the version.
        """;

    /// <summary>The arguments win over the environment, the environment over the defaults.</summary>
    /// <exception cref="ArgumentException">Unknown command or option, a missing value, or an address that is not <c>host:port</c>.</exception>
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
                case "serve" or "health" when !commandSeen && inline is null:
                    kind = name == "serve" ? CommandKind.Serve : CommandKind.Health;
                    commandSeen = true;
                    break;
                default:
                    throw new ArgumentException(
                        name.StartsWith('-')
                            ? $"The option '{name}' is not known. Run mapvolt --help to see the options."
                            : $"The command '{name}' is not known. Run mapvolt --help to see the commands."
                    );
            }
        }

        config ??= NonEmpty(environment(ConfigVariable));
        listen ??= NonEmpty(environment(ListenVariable)) ?? DefaultListen;
        CheckListen(listen);
        return new CommandLine(kind, config, listen);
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
        return i + 1 < args.Length
            ? args[++i]
            : throw new ArgumentException($"{name} needs a value, for example {example}. Add the value after {name}.");
    }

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
}
