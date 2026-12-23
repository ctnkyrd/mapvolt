namespace Mapvolt.Host.Tests;

/// <summary>How <c>status</c>, <c>show</c> and <c>history</c> are written, and how the program writes them itself.</summary>
[Trait("Package", "Admin")]
public sealed class AdminCommandLineTests : IDisposable
{
    private readonly AdminRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static async Task<(int Code, string Output, string Error)> OfAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        return (await Cli.RunAsync(args, output, error), output.ToString(), error.ToString());
    }

    /// <summary>A value may be a password in the wrong place, so no refusal repeats one.</summary>
    [Theory]
    [InlineData("status hunter2")]
    [InlineData("status --hunter2=1")]
    [InlineData("status --config hunter2")]
    [InlineData("--config hunter2 status")]
    [InlineData("history --listen hunter2")]
    [InlineData("--listen=127.0.0.1:1 history")]
    [InlineData("history 3")]
    [InlineData("show 1 2")]
    [InlineData("show hunter2")]
    [InlineData("show 0")]
    [InlineData("show -1")]
    [InlineData("show +1")]
    [InlineData("show 1.0")]
    [InlineData("show ١")]
    [InlineData("show 99999999999999999999")]
    [InlineData("status --data-dir")]
    [InlineData("status --data-dir=")]
    [InlineData("show --data-dir --hunter2")]
    [InlineData("status show")]
    [InlineData(
        "status --data-dir hunter2 --data-dir hunter2",
        "mapvolt: --data-dir is given more than once. A command takes one data directory: remove all but one.\n"
    )]
    [InlineData(
        "--data-dir hunter2 status --data-dir hunter2",
        "mapvolt: --data-dir is given more than once. A command takes one data directory: remove all but one.\n"
    )]
    public async Task Wrong_use_is_64_and_repeats_no_value(string args, string? text = null)
    {
        var (code, output, error) = await OfAsync(args.Split(' '));

        Assert.Equal((64, ""), (code, output));
        Assert.StartsWith("mapvolt: ", error, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", error.Replace("'--hunter2'", ""), StringComparison.Ordinal);
        Assert.Equal(text ?? error, error);
    }

    /// <summary>The folder is the only address: without the option and the variable it is the one that a server takes.</summary>
    [Fact]
    public async Task Without_an_address_the_default_folder_is_asked()
    {
        foreach (var command in new[] { "status", "show", "history" })
        {
            var line = CommandLine.Parse([command], _ => null);
            Assert.Equal(
                (command, "/var/lib/mapvolt"),
                (line.Command.ToString().ToLowerInvariant(), line.DataDirectory)
            );
            Assert.Equal("a", CommandLine.Parse([command, "--data-dir", "a"], _ => "b").DataDirectory);
            Assert.Equal("a", CommandLine.Parse(["--data-dir=a", command], _ => "b").DataDirectory);
        }
        _rig.Data = _rig.Folder.File("not there");
        Assert.Equal(AdminRig.NoServer(_rig.Data), await _rig.FailsAsync("status"));
        Assert.False(Path.Exists(_rig.Data));
    }

    /// <summary>A path may hold what a terminal obeys.</summary>
    [Fact]
    public async Task A_folder_is_shown_with_numbers_for_signs_that_nobody_sees()
    {
        var error = await _rig.FailsAsync("status", "--data-dir", "/nowhere/\u001b[2J\nmapvolt: ready");

        Assert.StartsWith(
            @"mapvolt: No running server answers for the data directory /nowhere/\u001B[2J\u000Amapvolt: ready. ",
            error,
            StringComparison.Ordinal
        );
    }

    /// <summary>A command that is printed can be copied: with the folder that was given, and as this program was started.</summary>
    [Fact]
    public async Task A_printed_command_works_as_it_stands()
    {
        _rig.Folder.ApplyMany("one");
        _rig.MoveTo("my maps");
        var data = _rig.Data;
        await using var host = await _rig.ServeAsync();
        var dll = Path.Combine(AppContext.BaseDirectory, "mapvolt.dll");
        var container = new Dictionary<string, string> { ["DOTNET_RUNNING_IN_CONTAINER"] = "true" };
        var none = new Dictionary<string, string> { ["DOTNET_RUNNING_IN_CONTAINER"] = "" };

        var option = $"history --data-dir \"{data}\"";
        await SaysAsync($"mapvolt {option}", "mapvolt", container, "show", "9", "--data-dir", data);
        await SaysAsync($"dotnet {dll} history", "dotnet", none, dll, "show", "9");
        await SaysAsync(
            $"docker exec -i <container> dotnet {dll} {option}",
            "dotnet",
            container,
            dll,
            "show",
            "9",
            "--data-dir",
            data
        );

        async Task SaysAsync(string printed, string file, Dictionary<string, string> environment, params string[] args)
        {
            file =
                file == "mapvolt"
                    ? Path.Combine(AppContext.BaseDirectory, file)
                    : Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? file;
            var ran = await _rig.RunAsync(file, args, environment);
            Assert.Equal((1, $"mapvolt: There is no revision 9. List them with {printed}.\n"), (ran.Code, ran.Error));
        }
    }
}
