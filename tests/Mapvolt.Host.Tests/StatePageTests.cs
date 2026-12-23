using System.Net;
using System.Text.RegularExpressions;
using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Projection;
using Microsoft.Extensions.DependencyInjection;

namespace Mapvolt.Host.Tests;

/// <summary>What a person and a monitor see over HTTP while layers cannot be drawn. No database is needed.</summary>
public sealed class StatePageTests
{
    private const string Off = " (cannot be drawn now)";

    /// <summary>The server as it is built, with two databases behind a closed port.</summary>
    [Fact]
    public async Task With_all_sources_down_the_server_answers_and_its_pages_list_every_layer()
    {
        const string Variable = "MAPVOLT_STATE_PAGE_TEST_DB";
        Environment.SetEnvironmentVariable(Variable, "Host=127.0.0.1;Port=1;Username=nobody;Password=pa55word");
        await using var host = await RunningHost.StartAsync(LoopRig.Document.Replace("LOOP_NOT_USED", Variable));
        Environment.SetEnvironmentVariable(Variable, null); // it was read at the start

        Assert.Equal(
            (200, """{"status":"degraded","sources":["city","land"],"unavailable_layers":3}"""),
            await GetAsync(host, "/health/ready")
        );
        Assert.Equal(["lakes" + Off, "parks" + Off, "roads" + Off], await LayersAsync(host));
        var map = "&LAYERS=parks&STYLES=&CRS=EPSG:3857&BBOX=0,0,256,256&WIDTH=256&HEIGHT=256&FORMAT=image/png";
        var (status, text) = await GetAsync(host, "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap" + map);
        Assert.Equal(503, status);
        Assert.Contains("Its table in source land cannot be read at the moment.", text, StringComparison.Ordinal);
    }

    /// <summary>Here tables do not fit, so no source is named. One name is not allowed today; the page does not rely on that.</summary>
    [Fact]
    public async Task Health_counts_the_layers_that_are_off_and_the_start_page_marks_them_in_the_order_of_the_document()
    {
        const string Name = "<b>&\"ğöl</b>";
        await using var host = await RunningHost.StartAsync();
        await ShowAsync(host);
        Assert.Equal((200, """{"status":"ready"}"""), await GetAsync(host, "/health/ready"));
        var snapshot = await ShowAsync(host, "lakes", "roads");
        Assert.Equal((200, """{"status":"degraded","unavailable_layers":2}"""), await GetAsync(host, "/health/ready"));

        var lakes = snapshot.Unavailable[0];
        var renamed = lakes with { Definition = lakes.Definition with { Name = Name } };
        snapshot = snapshot with { Unavailable = [renamed, snapshot.Unavailable[1]] };
        host.Services.GetRequiredService<ServerState>().Activate(snapshot);
        Assert.Equal([Name + Off, "parks", "roads" + Off], await LayersAsync(host));
        Assert.DoesNotContain("<b>", (await GetAsync(host, "/")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_number_of_layers_on_the_start_page_counts_those_that_are_off()
    {
        await using var host = await RunningHost.StartAsync();
        await ShowAsync(host, "lakes", "roads");
        Assert.Contains("<p>3 layers, revision 0.</p>", (await GetAsync(host, "/")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_start_page_ends_its_list_after_100_layers_and_counts_the_others()
    {
        await using var host = await RunningHost.StartAsync();
        await ActivateAsync(host, LoopRig.Many(102), "l1", "l100", "l101");
        var layers = await LayersAsync(host);
        Assert.Equal(["l1" + Off, "l2"], layers[..2]);
        Assert.Equal(["l100" + Off, "and 2 more"], layers[99..]);
    }

    private static Task<Snapshot> ShowAsync(RunningHost host, params string[] dropped) =>
        ActivateAsync(host, LoopRig.Document, dropped);

    /// <summary>Activates the document as it is while these tables are dropped.</summary>
    private static async Task<Snapshot> ActivateAsync(RunningHost host, string text, params string[] dropped)
    {
        var rig = new LoopRig(l => dropped.Contains(l.Name) ? LoopRig.Dropped(l) : LoopRig.Fits(l));
        var document = ConfigurationDocument.Parse(text).Document!;
        var ct = TestContext.Current.CancellationToken;
        var result = await SnapshotCompiler.CompileActiveAsync(document, 0, rig, new ClosedFormProjection(), ct);
        host.Services.GetRequiredService<ServerState>().Activate(result.Snapshot);
        return result.Snapshot;
    }

    /// <summary>The items of the list of layers, as a reader sees them.</summary>
    private static async Task<string[]> LayersAsync(RunningHost host)
    {
        var (_, page) = await GetAsync(host, "/");
        Assert.DoesNotContain("No layers yet", page, StringComparison.Ordinal);
        var list = page.Split("<h2>Layers</h2>")[1].Split("</ul>")[0];
        var items = list.Split("<li>").Skip(1).Select(item => Regex.Replace(item, "</?(code|li)>", ""));
        return [.. items.Select(item => WebUtility.HtmlDecode(item))];
    }

    private static async Task<(int Status, string Text)> GetAsync(RunningHost host, string path)
    {
        using var answer = await host.Client.GetAsync(path, TestContext.Current.CancellationToken);
        return ((int)answer.StatusCode, await answer.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
}
