using System.Text.RegularExpressions;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Many requests at once, also while the snapshot changes.</summary>
public sealed class ParallelTests
{
    private const int Threads = 16;

    /// <summary>
    /// Revision, cache header and content of one answer come from one snapshot, whichever it was. The title of the
    /// server stands in the start of the document, that of the layer in the part that all requests share.
    /// </summary>
    [Fact]
    public async Task An_answer_never_mixes_two_snapshots()
    {
        await using var server = TestServer.Start();
        var calm = Snapshot(Server(title: "calm"), Layer("a", title: "calm")) with { Revision = 1 };
        var outage = Snapshot(Server(title: "outage"), Layer("a", title: "outage")).Without(["a"]) with
        {
            Revision = 2,
        };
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
                var titles = Regex.Matches(body, ":Title>([a-z]+)<").Select(match => match.Groups[1].Value);
                var revision = response.Headers.GetValues("Mapvolt-Revision").Single();
                seen.AddOrUpdate($"{string.Join(' ', titles)} {revision} {response.Headers.CacheControl}", 1, (_, n) =>
                    n + 1
                );
            }
        );
        await stop.CancelAsync();
        await changes;

        Assert.Equal(
            ["calm calm 1 max-age=60, private", "outage outage 2 no-store"],
            seen.Keys.Order(StringComparer.Ordinal)
        );
    }
}
