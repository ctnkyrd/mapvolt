using System.Diagnostics;
using Mapvolt.Acceptance.Tests.Support;
using Mapvolt.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Mapvolt.Acceptance.Tests;

/// <summary>
/// Criterion 11: what a client leaves behind when it goes. A locked table keeps the query of a map running for as long
/// as the test needs, so nothing here depends on luck.
/// </summary>
[Trait("Criterion", "11")]
public sealed class Criterion11_DisconnectTests(TestDatabase database)
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    private static readonly string Layers = """
          gate:
            source: city
            table: mapvolt_acceptance.gate
            styles: { default: { rules: [ { fill: "#1040c0" } ] } }
          compass:
            source: city
            table: mapvolt_acceptance.compass
            styles: { default: { rules: [ { fill: "#d02010" } ] } }
          parcels:
            source: city
            table: cadastre.parcels
            styles: { default: { rules: [ { fill: "#b08060", stroke: { color: "#604020", width: 1 } } ] } }
        """;

    [Fact]
    public async Task No_query_runs_one_second_after_the_client_has_gone()
    {
        await using var server = await StartAsync();
        await using var gate = await database.LockAsync("mapvolt_acceptance.gate");
        using var client = new CancellationTokenSource();
        var request = server.Client.GetAsync(MapQuery.Of("compass", "gate").ToString(), client.Token);
        await gate.UntilWaitingAsync(waiting => waiting > 0, Soon, "The map must reach the database");

        await client.CancelAsync();

        await gate.UntilWaitingAsync(
            waiting => waiting == 0,
            TimeSpan.FromSeconds(1),
            "No query may run 1 s after the client has gone"
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
    }

    /// <summary>
    /// 20 rounds of 10 requests: 5 that are drawn and 5 that are cancelled. In even rounds the cancelled ones wait for
    /// the database, in odd ones they are somewhere in reading, drawing or writing, after a time that grows by 1 ms.
    /// </summary>
    [Fact]
    public async Task After_200_requests_half_of_them_cancelled_all_memory_is_back()
    {
        await using var server = await StartAsync();
        var budget = server.Services.GetService<IMemoryBudget>();
        Assert.True(
            budget is not null,
            "The server does not register IMemoryBudget, so nobody can see what is in use."
        );
        // Before the first request nothing is in use. Later a request may still be returning its memory.
        var free = MemoryProbe.LargestLease(budget);
        var compass = MapQuery.Of("compass");
        var parcels = MapQuery.Of("parcels").Box(3600000, 4800000, 3601024, 4801024).Size(1024, 1024);
        var expected = await server.GetMapFileAsync(compass);
        _ = await server.GetMapFileAsync(parcels);

        for (var round = 0; round < 20; round++)
        {
            var waits = round % 2 == 0;
            await using var gate = waits ? await database.LockAsync("mapvolt_acceptance.gate") : null;
            using var leaving = new CancellationTokenSource();
            var query = (waits ? MapQuery.Of("gate") : parcels).ToString();
            var cancelled = Enumerable.Range(0, 5).Select(_ => server.Client.GetAsync(query, leaving.Token)).ToArray();
            var drawn = Enumerable.Range(0, 5).Select(_ => server.GetMapFileAsync(compass)).ToArray();
            if (gate is not null)
            {
                await gate.UntilWaitingAsync(waiting => waiting > 0, Soon, "The maps must reach the database");
                await leaving.CancelAsync();
            }
            else
            {
                leaving.CancelAfter(round);
            }

            Assert.All(await Task.WhenAll(drawn), file => Assert.Equal(expected, file));
            foreach (var request in cancelled)
            {
                try
                {
                    (await request).Dispose(); // was faster than the cancellation
                    Assert.False(waits, "A map of a locked table cannot have an answer.");
                }
                catch (OperationCanceledException)
                {
                    // as intended
                }
            }
        }

        await AssertAllFreeAsync(budget, free);
        Assert.Equal(expected, await server.GetMapFileAsync(compass));
    }

    private static async Task AssertAllFreeAsync(IMemoryBudget budget, long expected)
    {
        var watch = Stopwatch.StartNew();
        long free;
        while ((free = MemoryProbe.LargestLease(budget)) != expected)
        {
            Assert.True(watch.Elapsed < Soon, $"{expected - free} bytes are still accounted for after {Soon}.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private Task<TestServer> StartAsync()
    {
        _ = database.ConnectionString;
        return TestServer.StartAsync(Documents.WithLayers(Layers));
    }
}
