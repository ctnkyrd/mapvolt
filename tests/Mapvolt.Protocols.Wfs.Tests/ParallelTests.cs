using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Many requests at once, also while the snapshot changes.</summary>
public sealed class ParallelTests
{
    private const int Threads = 16;

    /// <summary>Revision, cache header and content of one answer come from one snapshot, whichever it was.</summary>
    [Fact]
    public async Task An_answer_never_mixes_two_snapshots()
    {
        await using var server = TestServer.Start();
        var calm = Full() with { Revision = 1, Server = Server(title: "calm") };
        var outage = Full().Without(["lakes"]) with { Revision = 2, Server = Server(title: "outage") };
        server.Snapshots.Current = calm;
        var ct = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var changes = Task.Run(
            () =>
            {
                for (var i = 0; !stop.IsCancellationRequested; i++)
                {
                    server.Snapshots.Current = i % 2 == 0 ? outage : calm;
                    Thread.SpinWait(200);
                }
            },
            ct
        );

        var seen = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        await Parallel.ForAsync(
            0,
            2_000,
            new ParallelOptions { MaxDegreeOfParallelism = Threads, CancellationToken = ct },
            async (_, token) =>
            {
                using var response = await server.GetAsync(TestServer.GetCapabilities);
                var body = await response.Content.ReadAsStringAsync(token);
                var title = body.Contains("<ows:Title>calm<", StringComparison.Ordinal) ? "calm" : "outage";
                var revision = response.Headers.GetValues("Mapvolt-Revision").Single();
                seen.AddOrUpdate($"{title} {revision} {response.Headers.CacheControl}", 1, (_, n) => n + 1);
            }
        );
        await stop.CancelAsync();
        await changes;

        Assert.Equal(["calm 1 max-age=60, private", "outage 2 no-store"], seen.Keys.Order(StringComparer.Ordinal));
    }
}
