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

    private const string Twice =
        "--data-dir is given more than once. A command takes one data directory: remove all but one.";
    private const string OneNumber =
        "show takes the number of one revision, for example mapvolt show 41. List them with mapvolt history.";
    private const string Config =
        "--config is an option of serve. {0} takes --data-dir only. A server started with --config takes no commands.";
    private const string Listen = "--listen is an option of serve and health. {0} takes --data-dir only.";
    private const string OnlyData = "{0} takes --data-dir only.";

    /// <summary>A value may be a password in the wrong place, so no refusal repeats one.</summary>
    [Theory]
    [InlineData("status hunter2", OnlyData)]
    [InlineData("status --hunter2=1", OnlyData)]
    [InlineData("status --source hunter2", OnlyData)]
    [InlineData("status show", OnlyData)]
    [InlineData("history 3", OnlyData)]
    [InlineData("status --config hunter2", Config)]
    [InlineData("status --config=hunter2", Config)]
    [InlineData("--config hunter2 status", Config)]
    [InlineData("history --config hunter2", Config)]
    [InlineData("history --listen hunter2", Listen)]
    [InlineData("--listen=127.0.0.1:1 history", Listen)]
    [InlineData("--listen hunter2 status", Listen)]
    [InlineData("show 1 2", OneNumber)]
    [InlineData("show hunter2", OneNumber)]
    [InlineData("show --hunter2", OneNumber)]
    [InlineData("show 0", OneNumber)]
    [InlineData("show -1", OneNumber)]
    [InlineData("show +1", OneNumber)]
    [InlineData("show 1.0", OneNumber)]
    [InlineData("show ١", OneNumber)]
    [InlineData("show 99999999999999999999", OneNumber)]
    [InlineData("status --data-dir hunter2 --data-dir hunter2", Twice)]
    [InlineData("--data-dir hunter2 status --data-dir hunter2", Twice)]
    public async Task Wrong_use_is_64_and_repeats_no_value(string args, string text)
    {
        var words = args.Split(' ');
        var command = words.First(w => w is "status" or "history" or "show");

        Assert.Equal((64, "", $"mapvolt: {text.Replace("{0}", command)}\n"), await OfAsync(words));
    }

    /// <summary><c>show</c> takes a number too, so here only the parts of the sentence stand that are true for it.</summary>
    [Theory]
    [InlineData("show --config hunter2", "--config is an option of serve. ")]
    [InlineData("--listen hunter2 show 1", "--listen is an option of serve and health. ")]
    [InlineData("status --data-dir", "--data-dir needs a value")]
    [InlineData("status --data-dir=", "--data-dir needs a value")]
    [InlineData("show --data-dir --hunter2", "--data-dir needs a value")]
    public async Task Other_wrong_use_is_64_and_names_the_option(string args, string start)
    {
        var (code, output, error) = await OfAsync(args.Split(' '));

        Assert.Equal((64, ""), (code, output));
        Assert.StartsWith("mapvolt: " + start, error, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", error, StringComparison.Ordinal);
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
