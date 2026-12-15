using System.Xml.Linq;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.Extensions.Logging;
using static Mapvolt.Protocols.Wfs.Tests.FeatureServer;
using static Mapvolt.Protocols.Wfs.Tests.Filters;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Tests 21, 22, 23, 26 and 32: nothing hidden leaks, mistakes come in their order, nothing is left behind.</summary>
public sealed class GetFeatureSafetyTests
{
    private static readonly Compare _konut = new("kind", CompareOperator.Equal, "konut");

    /// <summary>Test 21: the bytes of a missing column, and the source is not asked.</summary>
    [Fact]
    public async Task A_hidden_column_gives_the_bytes_of_a_missing_one()
    {
        string[] places =
        [
            "&PROPERTYNAME=owner",
            "&FILTER=" + Uri.EscapeDataString(Wrap(Compare("PropertyIsEqualTo", "owner", "x"))),
            "&FILTER="
                + Uri.EscapeDataString(
                    Wrap("<fes:PropertyIsNull><fes:ValueReference>owner</fes:ValueReference></fes:PropertyIsNull>")
                ),
            "&FILTER="
                + Uri.EscapeDataString(
                    Wrap(
                        Compare(
                            "PropertyIsLike",
                            "owner",
                            "a*",
                            attributes: " wildCard=\"*\" singleChar=\".\" escapeChar=\"!\""
                        )
                    )
                ),
        ];
        await using var server = Start();

        foreach (var more in places)
        {
            var bodies = new List<string>();
            foreach (var hiding in new[] { "hidden", "unreadable", "missing" })
            {
                server.Snapshots.Current = GetFeatureTableTests.Owner(hiding);
                using var response = await server.GetAsync(Get + more);
                Assert.Equal(400, (int)response.StatusCode);
                bodies.Add(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            }
            Assert.Single(bodies.Distinct());
            Assert.Equal(NoProperty("parcels", "owner"), XElement.Parse(bodies[0]).Value);
        }
        Assert.Empty(server.Source.Queries);
    }

    /// <summary>
    /// Test 22 without a database: the filter of the layer goes with every query, untouched, whatever the request
    /// asks. A real database checks the rows in part 10c.
    /// </summary>
    [Fact]
    public async Task The_filter_of_the_layer_goes_with_every_query()
    {
        var parcels = Document.Layers["parcels"];
        var layer = parcels with { Definition = parcels.Definition with { Filter = _konut } };
        await using var server = Start(Snapshot(null, layer));
        var always = Uri.EscapeDataString(
            Wrap(
                "<fes:Or><fes:PropertyIsNull><fes:ValueReference>kind</fes:ValueReference></fes:PropertyIsNull><fes:Not><fes:PropertyIsNull><fes:ValueReference>kind</fes:ValueReference></fes:PropertyIsNull></fes:Not></fes:Or>"
            )
        );

        foreach (var more in new[] { "", "&FILTER=" + always, "&BBOX=1,2,3,4", "&BBOX=200,0,210,10,CRS:84" })
        {
            await AnswerAsync(server, Get + more);
            await AnswerAsync(server, Get + more + "&RESULTTYPE=hits");
        }

        Assert.Equal(8, server.Source.Queries.Count);
        Assert.All(server.Source.Queries, query => Assert.Equal(_konut, query.Layer.Definition.Filter));
        Assert.Equal("Or(IsNull(kind), Not(IsNull(kind)))", Text(server.Source.Queries.ElementAt(2).Filter!));
    }

    /// <summary>Test 23: for WMS only, unknown, and away are the same for a client of WFS.</summary>
    [Fact]
    public async Task A_layer_without_wfs_is_one_that_does_not_exist_also_while_it_is_away()
    {
        await using var server = Start(Full());
        var unknown = await server.GetErrorAsync(Get.Replace("parcels", "nothing", StringComparison.Ordinal));

        var wms = await server.GetErrorAsync(Get.Replace("parcels", "rivers", StringComparison.Ordinal));
        server.Snapshots.Current = Full().Without(["rivers"]);
        var away = await server.GetErrorAsync(Get.Replace("parcels", "rivers", StringComparison.Ordinal));

        Assert.Equal(unknown with { Text = unknown.Text.Replace("nothing", "rivers", StringComparison.Ordinal) }, wms);
        Assert.Equal(wms, away);
    }

    /// <summary>Test 26 over HTTP: the steps before the reader, and the layer that is away.</summary>
    [Theory]
    [InlineData("SERVICE=WMS&REQUEST=GetFeature&TYPENAMES=mapvolt:parcels&COUNT=1&COUNT=2", 400, "count")]
    [InlineData("SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&SORTBY=ad", 400, "SORTBY")]
    [InlineData("SERVICE=WFS&VERSION=1.1.0&REQUEST=GetFeature&COUNT=x", 400, "version")]
    [InlineData("SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=nothing&COUNT=x", 400, "typenames")]
    [InlineData(Get + "&COUNT=x", 400, "count")]
    [InlineData(Get + "&PROPERTYNAME=owner", 503, null)]
    [InlineData(Get + "&SRSNAME=EPSG:9999", 503, null)]
    [InlineData(Get + "&FILTER=%3Cx", 503, null)]
    public async Task The_first_mistake_comes_before_an_outage(string query, int status, string? locator)
    {
        await using var server = Start(Document.Without(["parcels"]));

        Assert.Equal(locator, (await server.GetErrorAsync(query, status)).Locator);
        Assert.Empty(server.Source.Queries);
    }

    /// <summary>
    /// Test 32: the client leaves while the source works. The query ends at once, not at the deadline, which is far
    /// beyond the wait of the test. The log has no error.
    /// </summary>
    [Fact]
    public async Task A_client_that_leaves_during_the_query_leaves_nothing_behind()
    {
        var limits = Document.Server.Limits with { Deadline = TimeSpan.FromHours(1) };
        await using var server = Start(Document with { Server = Document.Server with { Limits = limits } });
        var asked = new TaskCompletionSource();
        server.Source.BeforeRows = async ct =>
        {
            asked.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        using var leave = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var request = server.Client.GetAsync($"/wfs?{Get}", leave.Token);
        await Task.WhenAny(asked.Task, request);
        Assert.True(asked.Task.IsCompleted, "The source was never asked.");
        await leave.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await TestServer.UntilAsync(() => server.Finished == 1, "the end of a request whose client left");
        server.AssertIdle();
        Assert.DoesNotContain(server.Log.OfMapvolt, line => line.Level >= LogLevel.Information);
    }

    /// <summary>Test 32: the page is ready and the client leaves while it is sent, or reads too slowly.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_client_that_leaves_during_the_page_leaves_nothing_behind(bool readsNothing)
    {
        var rule = new SlowClientRule(80_000, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        await using var server = TestServer.Start(rule);
        server.Snapshots.Current = Document;
        server.Source.Rows = FakeFeatures.Numbered(2_000, length: 2_000); // about 4 MB

        var response = await server.Client.GetAsync(
            $"/wfs?{Get}",
            HttpCompletionOption.ResponseHeadersRead,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(200, (int)response.StatusCode);
        if (readsNothing)
        {
            await TestServer.UntilAsync(() => server.Finished == 1, "the end of a client that reads nothing");
        }
        response.Dispose();

        await TestServer.UntilAsync(() => server.Finished == 1, "the end of a client that left");
        server.AssertIdle();
    }

    [Fact]
    public async Task Head_and_hits_leave_nothing_behind()
    {
        await using var server = Start();

        using (await server.SendAsync(HttpMethod.Head, Get)) { }
        using (await server.SendAsync(HttpMethod.Head, Get + "&RESULTTYPE=hits")) { }
        await AnswerAsync(server, Get + "&RESULTTYPE=hits");

        await TestServer.UntilAsync(() => server.Finished == 3, "the end of all requests");
        server.AssertIdle();
        Assert.Equal(3, server.Source.Queries.Count);
    }
}
