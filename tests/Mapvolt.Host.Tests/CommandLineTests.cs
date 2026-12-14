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
    [InlineData("frobnicate", "The command 'frobnicate' is not known")]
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

    [Theory]
    [InlineData("8080")]
    [InlineData(":8080")]
    [InlineData("127.0.0.1:")]
    [InlineData("127.0.0.1:65536")]
    [InlineData("127.0.0.1:-1")]
    [InlineData("a b:80")]
    [InlineData("a/b:80")]
    public void A_listen_address_from_the_environment_is_checked_as_well(string listen)
    {
        var error = Assert.Throws<ArgumentException>(() =>
            CommandLine.Parse(["serve"], Environment(("MAPVOLT_LISTEN", listen)))
        );

        Assert.Contains(listen, error.Message, StringComparison.Ordinal);
        Assert.Contains("MAPVOLT_LISTEN", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("127.0.0.1:0", "http://127.0.0.1:0")]
    [InlineData("localhost:65535", "http://localhost:65535")]
    [InlineData("[::1]:8080", "http://[::1]:8080")]
    [InlineData("0.0.0.0:8080", "http://0.0.0.0:8080")]
    public void The_url_for_the_server_keeps_host_and_port(string listen, string url) =>
        Assert.Equal(url, CommandLine.Parse(["--listen", listen], None).ListenUrl);
}
