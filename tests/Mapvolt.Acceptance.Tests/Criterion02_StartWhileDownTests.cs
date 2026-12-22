using System.Net;
using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>Section 1.4, "Start": a source that is down from the beginning costs only its own layers.</summary>
[Trait("Criterion", "2")]
public sealed class Criterion02_StartWhileDownTests(TestDatabase database)
{
    [Fact]
    public async Task With_one_source_down_the_server_starts_and_draws_the_layers_of_the_other()
    {
        await using var relay = DatabaseRelay.Closed(database);
        await using var server = await TestServer.StartAsync(
            $$"""
            version: 1
            sources:
              city: { type: postgis, connection: "env:{{TestDatabase.Variable}}" }
              harbour: { type: postgis, connection: "env:{{relay.Variable}}" }
            layers:
              piers: { source: harbour, table: mapvolt_acceptance.compass }
              streets: { source: city, table: mapvolt_acceptance.compass, styles: { default: { rules: [ { fill: "#1040c0" } ] } } }
            """
        );

        Assert.Equal(
            """{"status":"degraded","sources":["harbour"],"unavailable_layers":1}""",
            await server.Client.GetStringAsync("/health/ready", TestContext.Current.CancellationToken)
        );
        var map = await server.GetMapAsync(MapQuery.Of("streets"));
        Assert.Equal(Pixel.Of("#1040c0"), map[60, 36]);
        foreach (var layers in new[] { "piers", "streets,piers" })
        {
            var error = await server.GetErrorAsync(MapQuery.Of(layers.Split(',')));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, error.Status);
            Assert.Contains(
                "Layer piers cannot be drawn now, so no map was drawn. Its table in source harbour cannot be read at the moment.",
                error.Text,
                StringComparison.Ordinal
            );
        }
    }
}
