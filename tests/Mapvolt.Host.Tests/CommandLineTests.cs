namespace Mapvolt.Host.Tests;

public sealed class CommandLineTests
{
    private static string? None(string _) => null;

    private static Func<string, string?> Environment(params (string Name, string Value)[] variables) =>
        name => variables.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    [Fact]
    public void No_command_means_serve_on_localhost_without_a_document()
    {
        var line = CommandLine.Parse([], None);

        Assert.Equal(CommandKind.Serve, line.Command);
        Assert.Null(line.ConfigFile);
        Assert.Equal("127.0.0.1:8080", line.Listen);
        Assert.Equal("http://127.0.0.1:8080", line.ListenUrl);
    }

    [Theory]
    [InlineData("serve", "--config", "a.yaml", "--listen", "0.0.0.0:9000")]
    [InlineData("--config", "a.yaml", "--listen", "0.0.0.0:9000")]
    [InlineData("serve", "--config=a.yaml", "--listen=0.0.0.0:9000")]
    public void Options_are_read_with_a_space_or_an_equals_sign(params string[] args)
    {
        var line = CommandLine.Parse(args, None);

        Assert.Equal(CommandKind.Serve, line.Command);
        Assert.Equal("a.yaml", line.ConfigFile);
        Assert.Equal("0.0.0.0:9000", line.Listen);
    }

    [Fact]
    public void The_environment_fills_in_what_the_arguments_leave_out()
    {
        var line = CommandLine.Parse(
            ["serve"],
            Environment(("MAPVOLT_CONFIG", "env.yaml"), ("MAPVOLT_LISTEN", "0.0.0.0:8080"))
        );

        Assert.Equal("env.yaml", line.ConfigFile);
        Assert.Equal("0.0.0.0:8080", line.Listen);
    }

    [Fact]
    public void The_arguments_win_over_the_environment()
    {
        var line = CommandLine.Parse(
            ["--config", "arg.yaml", "--listen", "127.0.0.1:1"],
            Environment(("MAPVOLT_CONFIG", "env.yaml"), ("MAPVOLT_LISTEN", "0.0.0.0:8080"))
        );

        Assert.Equal("arg.yaml", line.ConfigFile);
        Assert.Equal("127.0.0.1:1", line.Listen);
    }

    [Fact]
    public void An_empty_variable_counts_as_not_set()
    {
        var line = CommandLine.Parse([], Environment(("MAPVOLT_CONFIG", ""), ("MAPVOLT_LISTEN", "")));

        Assert.Null(line.ConfigFile);
        Assert.Equal("127.0.0.1:8080", line.Listen);
    }

    [Theory]
    [InlineData("--help", "Help")]
    [InlineData("-h", "Help")]
    [InlineData("--version", "Version")]
    [InlineData("health", "Health")]
    public void Commands_and_flags_are_recognised(string argument, string expected) =>
        Assert.Equal(expected, CommandLine.Parse([argument], None).Command.ToString());

    [Fact]
    public void Help_wins_even_when_the_rest_is_wrong()
    {
        Assert.Equal(CommandKind.Help, CommandLine.Parse(["--listen", "nonsense", "--help"], None).Command);
    }

    [Theory]
    [InlineData("frobnicate", "This command is not known")]
    [InlineData("--frobnicate", "The option '--frobnicate' is not known")]
    [InlineData("--config", "--config needs a value")]
    [InlineData("--listen", "--listen needs a value")]
    public void A_wrong_use_says_what_is_wrong_and_where_to_look(string argument, string text)
    {
        var error = Assert.Throws<ArgumentException>(() => CommandLine.Parse([argument], None));

        Assert.Contains(text, error.Message, StringComparison.Ordinal);
        Assert.True(
            error.Message.Contains("--help", StringComparison.Ordinal)
                || error.Message.Contains("Add the value", StringComparison.Ordinal)
        );
    }

    /// <summary>Whoever mixes up two options pastes a connection here, so a refusal never repeats the value.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("Host=db;Password=hunter2")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("8080")]
    [InlineData(":8080")]
    [InlineData("127.0.0.1:")]
    [InlineData("127.0.0.1:65536")]
    [InlineData("127.0.0.1:-1")]
    [InlineData("a b:80")]
    [InlineData("a/b:80")]
    public void A_wrong_listen_address_is_refused_and_not_shown(string listen)
    {
        const string Option =
            "The value of --listen is not host:port with a port from 0 to 65535. It is not shown, because it may hold a "
            + "password. Write it without http://, for example --listen 127.0.0.1:8080 or --listen 0.0.0.0:8080.";
        const string Variable =
            "The value of MAPVOLT_LISTEN is not host:port with a port from 0 to 65535. It is not shown, because it may "
            + "hold a password. Write it without http://, for example 127.0.0.1:8080 or 0.0.0.0:8080.";
        foreach (var command in new[] { "serve", "health" })
        {
            Refuses(Option, null, command, "--listen", listen);
            Refuses(Option, "127.0.0.1:1", command, "--listen=" + listen);
            Refuses(Option, "no address", "--listen", listen, command);
            if (listen.Length > 0) // an empty variable counts as not set
            {
                Refuses(Variable, listen, command);
            }
            // The variable is not read when the option is there.
            Assert.Equal("a:1", CommandLine.Parse([command, "--listen", "a:1"], _ => listen).Listen);
        }

        static void Refuses(string text, string? variable, params string[] args)
        {
            var environment = variable is null ? None : Environment(("MAPVOLT_LISTEN", variable));
            Assert.Equal(text, Assert.Throws<ArgumentException>(() => CommandLine.Parse(args, environment)).Message);
        }
    }

    [Theory]
    [InlineData("127.0.0.1:0", "http://127.0.0.1:0")]
    [InlineData("localhost:65535", "http://localhost:65535")]
    [InlineData("[::1]:8080", "http://[::1]:8080")]
    [InlineData("0.0.0.0:8080", "http://0.0.0.0:8080")]
    public void The_url_for_the_server_keeps_host_and_port(string listen, string url) =>
        Assert.Equal(url, CommandLine.Parse(["--listen", listen], None).ListenUrl);
}
