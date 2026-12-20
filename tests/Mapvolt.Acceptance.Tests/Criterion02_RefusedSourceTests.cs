using System.Diagnostics;
using System.Net;
using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>
/// Section 1.4, "Health": a source that stops answering, and that then does not answer a question of the server
/// either, has its maps refused at once with 503, instead of every map waiting for the deadline. The first answer to a
/// later question ends the refusal.
/// </summary>
[Trait("Criterion", "2")]
public sealed class Criterion02_RefusedSourceTests(TestDatabase database, ITestOutputHelper output)
{
    private const int Deadline = 2;

    private static readonly string Layers = """
          compass:
            source: city
            table: mapvolt_acceptance.compass
            styles: { default: { rules: [ { fill: "#d02010" } ] } }
        """;

    private const string Refusal =
        "Layer compass cannot be drawn now, so no map was drawn. Source city cannot be read at the moment. "
        + "Try again later, or ask without this layer.";

    /// <summary>The target of the contract for a refused map [target].</summary>
    private static readonly TimeSpan AtOnce = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Until refused: a map that waits for its deadline, a question at the latest 5 s after the last round, and a question
    /// that ends at the latest after the deadline and 5 s more. Twice that, for a busy machine.
    /// </summary>
    private static readonly TimeSpan RefusedWithin = TimeSpan.FromSeconds(2 * (Deadline + 5 + Deadline + 5));

    [Fact]
    public async Task A_database_that_swallows_every_packet_has_its_maps_refused_at_once_until_it_answers_again()
    {
        await using var relay = DatabaseRelay.Opened(database);
        await using var server = await TestServer.StartAsync(
            Documents.WithLayers(Layers, $"limits: {{ deadline: {Deadline}s }}", relay.Variable)
        );
        var query = MapQuery.Of("compass");
        Assert.Equal(Pixel.Of("#d02010"), (await server.GetMapAsync(query))[60, 36]); // the facts are known

        relay.Silence();
        var watch = Stopwatch.StartNew();
        var (error, took) = await TimedErrorAsync(server, query);
        while (took >= AtOnce || error.Text != Refusal)
        {
            // Not refused yet: the map waited for its deadline, or found no free connection.
            Assert.True(watch.Elapsed < RefusedWithin, $"Maps are still not refused after {watch.Elapsed}: {error}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
            (error, took) = await TimedErrorAsync(server, query);
        }
        output.WriteLine($"refused after {watch.Elapsed.TotalSeconds:0.0} s, the map in {took.TotalMilliseconds:0} ms");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.Status);
        Assert.Equal(Refusal, error.Text);
        Assert.Null(error.Code);
        Assert.Equal(TimeSpan.FromSeconds(5), error.RetryAfter);
        for (var i = 0; i < 5; i++)
        {
            (error, took) = await TimedErrorAsync(server, query);
            Assert.True(took < AtOnce, $"A refused map took {took}.");
            Assert.Equal(Refusal, error.Text);
        }

        relay.Resume();
        var back = await server.UntilMapAsync(query, TimeSpan.FromSeconds(Deadline + 5 + 5 + 5));
        Assert.Equal(Pixel.Of("#d02010"), back[60, 36]);
    }

    private static async Task<(WmsError Error, TimeSpan Took)> TimedErrorAsync(TestServer server, MapQuery query)
    {
        var watch = Stopwatch.StartNew();
        var error = await server.GetErrorAsync(query);
        return (error, watch.Elapsed);
    }
}
