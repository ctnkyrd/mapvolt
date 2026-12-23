using System.Net;
using System.Text.RegularExpressions;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The program as the image starts it: <c>dotnet mapvolt.dll</c>, with the variable that the base image sets. A command
/// in a container cannot read a file of the host, so what it prints has another form there.
/// </summary>
internal static class InContainer
{
    public static string Library => Path.Combine(AppContext.BaseDirectory, "mapvolt.dll");

    public static string Dotnet => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

    public static Dictionary<string, string> Variables => new() { ["DOTNET_RUNNING_IN_CONTAINER"] = "true" };

    /// <summary>For a rig that starts the program with a shell: this takes its place, with the same arguments.</summary>
    public static string Shell => $"export DOTNET_RUNNING_IN_CONTAINER=true; exec '{Dotnet}' '{Library}' \"$@\"";
}

/// <summary>What <c>status</c>, <c>history</c> and the start page say when no document was applied yet, in a container.</summary>
[Trait("Package", "Admin")]
public sealed partial class ContainerTextTests : IDisposable
{
    private readonly AdminRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [GeneratedRegex("<pre>(.*?)</pre>", RegexOptions.Singleline)]
    private static partial Regex Block();

    /// <summary>Runs a printed line in a folder with the document, as if this machine were the container.</summary>
    private async Task WorksAsync(string printed, string exec)
    {
        Assert.StartsWith(exec + " dotnet ", printed, StringComparison.Ordinal);
        await File.WriteAllTextAsync(_rig.Folder.File("mapvolt.yaml"), "version: 1\n", Ct);
        var line = $"cd '{_rig.Folder.Path}' && '{InContainer.Dotnet}' {printed[(exec + " dotnet ").Length..]}";

        var ran = await _rig.RunAsync("/bin/sh", ["-c", line], InContainer.Variables);

        Assert.Equal((0, ""), (ran.Code, ran.Error));
        Assert.StartsWith("Revision 1 is active", await _rig.AnswerAsync("status"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("status", "No revision is active yet, so the server has no layers. Apply a document: ", false)]
    [InlineData("status", "No revision is active yet, so the server has no layers. Apply a document: ", true)]
    [InlineData("history", "No revision is stored yet. Apply a document: ", false)]
    [InlineData("history", "No revision is stored yet. Apply a document: ", true)]
    public async Task The_document_goes_into_the_container_as_input(string command, string says, bool isFolderGiven)
    {
        _rig.Data = _rig.Folder.File("my maps");
        await using var host = await _rig.ServeAsync();
        string[] option = isFolderGiven ? ["--data-dir", _rig.Data] : [];

        var ran = await _rig.RunAsync(
            InContainer.Dotnet,
            [InContainer.Library, command, .. option],
            InContainer.Variables
        );

        var folder = isFolderGiven ? $" --data-dir '{_rig.Data}'" : "";
        var apply = $"docker exec -i <container> dotnet {InContainer.Library} apply -{folder} < mapvolt.yaml";
        Assert.Equal((0, "", $"{says}{apply}\n"), (ran.Code, ran.Error, ran.Text));
        await WorksAsync(apply, "docker exec -i <container>");
    }

    /// <summary>The folder comes from the variable, as in the image. The page tells how to start with a volume for it.</summary>
    [Fact]
    public async Task The_start_page_leads_to_a_container_with_a_connection_and_a_volume()
    {
        var folder = new Dictionary<string, string> { ["MAPVOLT_DATA_DIR"] = _rig.Data };
        await using var host = await HostProcess.StartWithAsync([], folder, shell: InContainer.Shell);

        var page = await host.Client.GetStringAsync("/", Ct);

        string[] commands =
        [
            StartPageTextTests.Export,
            "docker rm -f <container>",
            "docker run -d --name mapvolt --memory 1g --stop-timeout 15 -p 127.0.0.1:8080:8080 -e CITY_DB "
                + "-v mapvolt-data:/var/lib/mapvolt <image>",
            $"docker exec mapvolt dotnet {InContainer.Library} init --source env:CITY_DB > mapvolt.yaml",
            $"docker exec -i mapvolt dotnet {InContainer.Library} apply - < mapvolt.yaml",
        ];
        Assert.Equal(
            "No layers yet This server has no configuration document, so it publishes nothing. Start the container again "
                + "with the connection of a database user that can only read what may be public, and with a volume for the "
                + "data directory. Then let mapvolt write a draft: "
                + $"{string.Join(' ', commands[..4])} "
                + "Read the file: without clients every layer in it is public. Then make it the active revision: "
                + $"{commands[4]} "
                + "In CITY_DB, localhost is the container itself: use the address of the database.",
            StartPageTextTests.TextOf(page)
        );
        var lines = Block().Matches(page).SelectMany(b => WebUtility.HtmlDecode(b.Groups[1].Value).Split('\n'));
        Assert.Equal(commands, lines.Select(l => l.Trim()).Where(l => l.Length > 0)); // ready to copy
        await WorksAsync(commands[4], "docker exec -i mapvolt");
    }

    /// <summary>The server has the folder from the variable, and a terminal without it needs the option that the page names.</summary>
    [Fact]
    public async Task The_start_page_names_the_variable_of_the_folder_and_its_way_works()
    {
        var folder = new Dictionary<string, string> { ["MAPVOLT_DATA_DIR"] = _rig.Data };
        await using var host = await HostProcess.StartWithAsync([], folder);

        var page = StartPageTextTests.TextOf(await host.Client.GetStringAsync("/", Ct));

        Assert.Equal(StartPageTextTests.WithoutDocument, page);
        var file = _rig.Folder.File("mapvolt.yaml");
        await File.WriteAllTextAsync(file, "version: 1\n", Ct);
        var elsewhere = new Dictionary<string, string> { ["MAPVOLT_DATA_DIR"] = "" };
        var ran = await _rig.RunAsync(elsewhere, "apply", file, "--data-dir", _rig.Data);
        Assert.Equal((0, ""), (ran.Code, ran.Error));
    }
}
