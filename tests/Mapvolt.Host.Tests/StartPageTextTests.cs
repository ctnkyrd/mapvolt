using System.Net;
using System.Text.RegularExpressions;

namespace Mapvolt.Host.Tests;

/// <summary>What the start page of a server without layers says, as a reader sees it.</summary>
[Trait("Package", "Draft")]
public sealed partial class StartPageTextTests
{
    private const string Export = "export CITY_DB=\"Host=...;Port=5432;Database=...;Username=...;Password=...\"";
    private const string Init = "mapvolt init --source env:CITY_DB --output mapvolt.yaml";
    private const string Serve = "mapvolt serve --config mapvolt.yaml";

    private const string WithoutDocument =
        "No layers yet This server has no configuration document, so it publishes nothing. Let mapvolt write a draft from "
        + "your database, with a database user that can only read what may be public: "
        + $"{Export} {Init} "
        + "Read the file: without clients every layer in it is public. Then stop this server and start it with the file: "
        + $"{Serve} "
        + "In a container, leave out --output and send the output to a file on the host. Then mount that file and pass "
        + "--config with its path.";
    private const string WithoutLayers =
        "No layers yet The configuration document has no layers. If mapvolt init wrote it, its comments say why and what "
        + "to do. After a change, restart the server.";

    [GeneratedRegex("</?code>")]
    private static partial Regex InALine();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();

    [GeneratedRegex("<pre>(.*?)</pre>", RegexOptions.Singleline)]
    private static partial Regex Block();

    private static async Task<string> PageAsync(string? document)
    {
        await using var host = await RunningHost.StartAsync(document);
        return await host.Client.GetStringAsync("/", TestContext.Current.CancellationToken);
    }

    /// <summary>From the first heading to the list of addresses, without tags.</summary>
    private static string TextOf(string page)
    {
        var text = Tag().Replace(InALine().Replace(page, ""), " ");
        text = Space().Replace(WebUtility.HtmlDecode(text), " ");
        var start = text.IndexOf("No layers yet", StringComparison.Ordinal);
        return text[start..text.IndexOf(" Listening on", StringComparison.Ordinal)];
    }

    [Fact]
    public async Task Without_a_document_the_page_leads_to_a_draft()
    {
        var page = await PageAsync(null);

        Assert.Equal(WithoutDocument, TextOf(page));
        var lines = Block().Matches(page).SelectMany(b => WebUtility.HtmlDecode(b.Groups[1].Value).Split('\n'));
        Assert.Equal([Export, Init, Serve], lines.Select(l => l.Trim()).Where(l => l.Length > 0)); // ready to copy
    }

    /// <summary>The second one ends as a draft without layers does.</summary>
    [Theory]
    [InlineData("version: 1")]
    [InlineData("# x\n\nversion: 1\n\nlayers:\n\n# y\n")]
    public async Task A_document_without_layers_is_not_called_missing(string document) =>
        Assert.Equal(WithoutLayers, TextOf(await PageAsync(document)));
}
