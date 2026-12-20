using System.Net;
using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>
/// Section 1.4, "Health": the state is kept per source. A success on one source does not clear the failure of another,
/// and a map that read nothing changes nothing.
/// </summary>
[Trait("Criterion", "2")]
public sealed class Criterion02_HealthPerSourceTests(TestDatabase database)
{
    [Fact]
    public async Task A_source_that_is_down_is_named_until_it_answers_itself()
    {
        await using var relay = DatabaseRelay.Opened(database);
        await using var server = await TestServer.StartAsync(
            $$"""
            version: 1
            sources:
              city: { type: postgis, connection: "env:{{TestDatabase.Variable}}" }
              harbour: { type: postgis, connection: "env:{{relay.Variable}}" }
            layers:
              streets: { source: city, table: mapvolt_acceptance.compass, styles: { default: { rules: [ { fill: "#1040c0" } ] } } }
              piers: { source: harbour, table: mapvolt_acceptance.compass, styles: { default: { rules: [ { fill: "#d02010" } ] } } }
              piers_close_up: { source: harbour, table: mapvolt_acceptance.compass, styles: { default: { rules: [
                { scale: { to: 100 }, fill: "#d02010" } ] } } }
            """
        );
        await AssertDrawnAsync(server, "piers", "#d02010");
        Assert.DoesNotContain("degraded", await ReadyAsync(server), StringComparison.Ordinal);

        await relay.CutAsync();
        var error = await server.GetErrorAsync(MapQuery.Of("piers"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.Status);
        Assert.Contains("harbour", error.Text, StringComparison.Ordinal);
        await AssertDegradedAsync(server, "after the failed map");

        await AssertDrawnAsync(server, "streets", "#1040c0");
        await AssertDegradedAsync(server, "after a map of the healthy source");

        // 1:3,571 is outside the range of the only rule, so the map is empty and nothing is read, also from the dead source.
        await AssertDrawnAsync(server, "piers_close_up", "#ffffff");
        await AssertDegradedAsync(server, "after a map whose layer is out of scale");

        await AssertDrawnAsync(server, "streets,piers_close_up", "#1040c0");
        await AssertDegradedAsync(server, "after a map of both, in which only the healthy source was read");

        relay.Open();
        // Its maps may be refused until the server has asked the source again: a question every 5 s, and one that
        // hangs ends at the latest after the deadline and 5 s more.
        var back = await server.UntilMapAsync(MapQuery.Of("piers"), TimeSpan.FromSeconds(20));
        Assert.Equal(Pixel.Of("#d02010"), back[60, 36]);
        Assert.DoesNotContain("degraded", await ReadyAsync(server), StringComparison.Ordinal);
    }

    private static async Task AssertDrawnAsync(TestServer server, string layers, string colour)
    {
        var map = await server.GetMapAsync(MapQuery.Of(layers.Split(',')));

        Assert.Equal(Pixel.Of(colour), map[60, 36]);
    }

    private static async Task AssertDegradedAsync(TestServer server, string when)
    {
        var body = await ReadyAsync(server);

        Assert.True(body.Contains("degraded", StringComparison.Ordinal), $"Not degraded {when}: {body}");
        Assert.True(body.Contains("harbour", StringComparison.Ordinal), $"The source is not named {when}: {body}");
        Wms.AssertNothingFromInside(body);
    }

    /// <summary>The status stays 200, so that nobody restarts a healthy server.</summary>
    private static async Task<string> ReadyAsync(TestServer server)
    {
        using var answer = await server.Client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        return await answer.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }
}
