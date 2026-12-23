namespace Mapvolt.Host.Tests;

/// <summary>Where the directory of revisions comes from: the option, the variable, or the default.</summary>
[Trait("Package", "Start")]
public sealed class DataDirectoryCommandTests
{
    private const string NoValue =
        "mapvolt: --data-dir needs a value, for example --data-dir /var/lib/mapvolt. Add the value after --data-dir.\n";

    private static string? Variable(string name) => name == "MAPVOLT_DATA_DIR" ? "from the variable" : null;

    private static async Task<(int Code, string Output, string Error)> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        return (await Cli.RunAsync(args, output, error), output.ToString(), error.ToString());
    }

    [Fact]
    public void The_option_wins_over_the_variable_and_the_variable_over_the_default()
    {
        string Of(Func<string, string?> environment, params string[] args) =>
            CommandLine.Parse(args, environment).DataDirectory;

        Assert.Equal("d", Of(Variable, "serve", "--data-dir", "d"));
        Assert.Equal("d", Of(Variable, "--data-dir=d"));
        Assert.Equal("d", Of(Variable, "--data-dir", "d", "serve", "--config", "a.yaml"));
        Assert.Equal("d", Of(Variable, "health", "--data-dir", "d"));
        Assert.Equal("-d", Of(Variable, "--data-dir=-d"));
        Assert.Equal("from the variable", Of(Variable));
        Assert.Equal("from the variable", Of(Variable, "serve", "--config", "a.yaml"));
        Assert.Equal("/var/lib/mapvolt", Of(_ => null));
        Assert.Equal("/var/lib/mapvolt", Of(_ => "127.0.0.1:1", "serve", "--data-dir", "/var/lib/mapvolt"));
        Assert.Equal("/var/lib/mapvolt", Of(name => name == "MAPVOLT_DATA_DIR" ? "" : null)); // empty counts as not set
    }

    /// <summary>A forgotten value would take the next option as its own and make a folder with that name.</summary>
    [Theory]
    [InlineData("serve", "--data-dir")]
    [InlineData("serve", "--data-dir=")]
    [InlineData("serve", "--data-dir", "")]
    [InlineData("--data-dir", "--listen", "127.0.0.1:0")]
    [InlineData("--data-dir", "-")]
    [InlineData("--data-dir", "-Password=hunter2")]
    public async Task An_option_without_a_value_is_wrong_use(params string[] args) =>
        Assert.Equal((64, "", NoValue), await RunAsync(args));

    /// <summary>Nobody can say which of the two was meant, also if they are equal.</summary>
    [Theory]
    [InlineData("--data-dir", "hunter2", "--data-dir", "hunter3")]
    [InlineData("--data-dir=hunter2", "serve", "--data-dir=hunter2")]
    [InlineData("--data-dir=hunter2", "--data-dir")]
    public async Task The_option_is_given_once(params string[] args)
    {
        var (code, output, error) = await RunAsync(args);

        Assert.Equal((64, ""), (code, output));
        Assert.StartsWith("mapvolt: --data-dir ", error, StringComparison.Ordinal);
        Assert.DoesNotContain("needs a value", error, StringComparison.Ordinal);
        Assert.DoesNotContain("init", error, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wrong_use_is_found_before_the_directory_is_touched()
    {
        using var folder = new Mapvolt.Config.Tests.RevisionFolder();
        var data = folder.File("data");

        Assert.Equal(64, (await RunAsync("serve", "--data-dir", data, "--listen", "nonsense")).Code);
        Assert.Equal(64, (await RunAsync("serve", "--data-dir", data, "--frobnicate")).Code);

        Assert.False(Path.Exists(data));
    }
}
