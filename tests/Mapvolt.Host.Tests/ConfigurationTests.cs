namespace Mapvolt.Host.Tests;

/// <summary>What the user sees when the document cannot be used, before any port is opened.</summary>
public sealed class ConfigurationTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mapvolt-host-tests-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Write(string text, string name = "mapvolt.yaml")
    {
        var file = Path.Combine(_folder, name);
        File.WriteAllText(file, text);
        return file;
    }

    [Fact]
    public void Every_error_is_one_line_in_the_form_file_line_column_text()
    {
        var file = Write("version: 1\nserver: { titel: x }\nlayers: { 2bad: { source: a, table: t } }\n");

        var error = Assert.Throws<StartupRefusedException>(() =>
            MapvoltHost.Build(["serve", "--config", file, "--listen", "127.0.0.1:0"])
        );

        Assert.True(error.Lines.Length >= 2, string.Join('\n', error.Lines));
        Assert.All(error.Lines, line =>
            Assert.Matches($@"^{System.Text.RegularExpressions.Regex.Escape(file)}:\d+:\d+: \S", line)
        );
        Assert.Contains(error.Lines, line => line.Contains("titel", StringComparison.Ordinal));
        Assert.Contains(error.Lines, line => line.Contains("2bad", StringComparison.Ordinal));
    }

    [Fact]
    public void A_file_that_does_not_exist_is_refused_with_its_name_and_what_to_do()
    {
        var file = Path.Combine(_folder, "missing.yaml");

        var error = Assert.Throws<StartupRefusedException>(() => MapvoltHost.Build(["serve", "--config", file]));

        var line = Assert.Single(error.Lines);
        Assert.StartsWith($"{file}: The file does not exist.", line, StringComparison.Ordinal);
    }

    [Fact]
    public void A_folder_instead_of_a_file_is_refused()
    {
        var error = Assert.Throws<StartupRefusedException>(() => MapvoltHost.Build(["serve", "--config", _folder]));

        Assert.Single(error.Lines);
    }

    [Fact]
    public void A_file_that_is_not_text_is_refused_and_says_utf8()
    {
        var file = Path.Combine(_folder, "binary.yaml");
        File.WriteAllBytes(file, [0x80, 0x81, 0xC0, 0xC1, 0xF5, 0x00]);

        var error = Assert.Throws<StartupRefusedException>(() => MapvoltHost.Build(["serve", "--config", file]));

        Assert.Contains("UTF-8", Assert.Single(error.Lines), StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_beyond_the_largest_size_is_refused_and_not_read_to_the_end()
    {
        var file = Path.Combine(_folder, "huge.yaml");
        File.WriteAllText(file, new string('#', ConfigFile.LargestChars + 10));

        var error = Assert.Throws<StartupRefusedException>(() => MapvoltHost.Build(["serve", "--config", file]));

        Assert.Contains("larger than 4 MB", Assert.Single(error.Lines), StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_file_is_an_error_of_the_document_and_not_a_crash()
    {
        var file = Write("");

        var error = Assert.Throws<StartupRefusedException>(() => MapvoltHost.Build(["serve", "--config", file]));

        Assert.NotEmpty(error.Lines);
    }

    [Fact]
    public void A_source_without_a_value_for_its_variable_is_refused_before_the_port_opens()
    {
        var file = Write(
            """
            version: 1
            sources:
              city: { type: postgis, connection: "env:MAPVOLT_HOST_TEST_NOT_SET" }
            """
        );

        var error = Assert.Throws<StartupRefusedException>(() =>
            MapvoltHost.Build(["serve", "--config", file, "--listen", "127.0.0.1:0"])
        );

        var line = Assert.Single(error.Lines);
        Assert.Contains("env:MAPVOLT_HOST_TEST_NOT_SET", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_program_ends_with_exit_code_1_and_prints_the_errors_to_the_error_stream_only()
    {
        var file = Write("version: 1\nserver: { titel: x }\n");
        var (output, error) = (new StringWriter(), new StringWriter());

        var code = await Cli.RunAsync(["serve", "--config", file, "--listen", "127.0.0.1:0"], output, error);

        Assert.Equal(1, code);
        Assert.Empty(output.ToString());
        Assert.StartsWith($"{file}:2:", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("frobnicate")]
    [InlineData("--frobnicate")]
    [InlineData("--listen")]
    public async Task A_wrong_use_ends_with_exit_code_64_and_a_helpful_line(string argument)
    {
        var (output, error) = (new StringWriter(), new StringWriter());

        var code = await Cli.RunAsync(["serve", argument], output, error);

        Assert.Equal(64, code); // section 1.4 of the specification
        Assert.Empty(output.ToString());
        Assert.StartsWith("mapvolt: ", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Help_and_version_end_with_exit_code_0_and_write_to_the_output()
    {
        var (output, error) = (new StringWriter(), new StringWriter());

        Assert.Equal(0, await Cli.RunAsync(["--help"], output, error));
        Assert.Contains("Usage: mapvolt", output.ToString(), StringComparison.Ordinal);
        output.GetStringBuilder().Clear();
        Assert.Equal(0, await Cli.RunAsync(["--version"], output, error));
        Assert.Matches(@"^mapvolt \d+\.\d+\.\d+\S*\r?\n$", output.ToString());
        Assert.Empty(error.ToString());
    }
}
