using System.Collections.Concurrent;
using System.Diagnostics;
using Mapvolt.Sources.PostGis;
using Mapvolt.Sources.PostGis.Tests;
using Mapvolt.Testing;
using static Mapvolt.Host.Tests.SwitchHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The switch between two documents with the same names, over HTTP and on a real database. Each request gets the old
/// configuration or the new one as a whole, and the header says which.
/// </summary>
public sealed class SwitchHttpTests(ITestOutputHelper output) : IClassFixture<SwitchDatabase>
{
    private static int Limit => new PostGisLimits().MaxConnections;
    private const string Changed = "The configuration changed while this request was waiting. Send it again.";

    /// <summary>What tells the schema in a page, in hits and in Capabilities.</summary>
    private static (string A, string B) MarksOf(string path) =>
        path switch
        {
            Json => ("places.3\"", "places.105\""),
            Hits => ("numberMatched=\"3\"", "numberMatched=\"5\""),
            _ => ("Schema a", "Schema b"),
        };

    /// <summary>The answer is of one configuration alone: that of its header.</summary>
    private static void IsWhole(SwitchHost host, string path, Got got, byte[] mapA, byte[] mapB)
    {
        Assert.True(got.Status == 200, $"{got.Status} for {path}: {got.Text}");
        var isA = host.SchemaOf(got) == 'a';
        if (path == Map)
        {
            Assert.Equal(isA ? mapA : mapB, got.Body);
            return;
        }
        var (a, b) = MarksOf(path);
        Assert.Contains(isA ? a : b, got.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(isA ? b : a, got.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Requests_that_wait_in_the_source_end_with_the_old_one_and_the_next_get_the_new_one()
    {
        await using var host = await StartAsync(file => Document('a', file));
        var mapA = (await host.GetAsync(Map)).Body;
        await using var holder = await SwitchDatabase.LockAsync();
        var (map, page) = (host.GetAsync(Map), host.GetAsync(Json));
        await SwitchDatabase.UntilWaitingAsync(2);

        await host.SwitchAsync(2, Document('b', host.Reference, deadline: 20));

        Assert.Equal(TimeSpan.FromSeconds(22), host.ShutdownTime);
        var mapB = (await host.GetAsync(Map)).Body;
        Assert.NotEqual(mapA, mapB);
        foreach (var path in new[] { Map, Json, Hits, Capabilities })
        {
            var got = await host.GetAsync(path);
            Assert.Equal("2", got.Revision);
            IsWhole(host, path, got, mapA, mapB);
        }
        Assert.False(map.IsCompleted || page.IsCompleted);
        var closing = host.All.UntilSettledAsync(TestContext.Current.CancellationToken);
        Assert.False(closing.IsCompleted); // the host counts them, so the old one is still open
        await holder.DisposeAsync();
        foreach (var (path, waited) in new[] { (Map, map), (Json, page) })
        {
            Assert.Equal(host.First, (await waited).Revision);
            IsWhole(host, path, await waited, mapA, mapB);
        }
    }

    [Fact]
    public async Task The_start_page_the_health_and_the_question_for_a_key_follow_the_switch()
    {
        await using var host = await StartAsync(file => Document('a', file));
        Assert.Contains("Schema a", (await host.GetAsync("/")).Text, StringComparison.Ordinal);

        await host.SwitchAsync(2, Document('b', host.Reference));
        Assert.Contains("Schema b", (await host.GetAsync("/")).Text, StringComparison.Ordinal);
        host.All.Active.State.SourceFailed("city_b");
        Assert.Contains("city_b", (await host.GetAsync("/health/ready")).Text, StringComparison.Ordinal);

        var restricted = Document('a', host.Reference)
            .Replace("layers:", "clients: { planning: {} }\nlayers:", StringComparison.Ordinal)
            .Replace("    source:", "    access: { planning: all }\n    source:", StringComparison.Ordinal);
        await host.SwitchAsync(3, restricted);
        foreach (var path in new[] { Map, Json, Capabilities })
        {
            var got = await host.GetAsync(path);
            Assert.Equal((401, "3", true), (got.Status, got.Revision, got.Asks));
        }
    }

    [Fact]
    public async Task Fifty_switches_under_load_mix_nothing_and_give_no_500()
    {
        const int Clients = 16,
            Switches = 50;
        await using var host = await StartAsync(file => Document('a', file));
        var mapA = (await host.GetAsync(Map)).Body;
        await host.SwitchAsync(2, Document('b', host.Reference));
        var mapB = (await host.GetAsync(Map)).Body;
        var over = false;
        var seen = new ConcurrentDictionary<string, int>();
        string[] paths = [Map, Json, Hits, Capabilities];
        var clients = Enumerable
            .Range(0, Clients)
            .Select(async client =>
            {
                for (var i = client; !Volatile.Read(ref over); i++)
                {
                    var (path, got) = (paths[i % 4], await host.GetAsync(paths[i % 4]));
                    seen.AddOrUpdate($"{got.Status}", 1, (_, n) => n + 1);
                    if (got.Status == 503)
                    {
                        Assert.Contains(Changed, got.Text, StringComparison.Ordinal);
                        continue;
                    }
                    seen.AddOrUpdate($"revision {got.Revision}", 1, (_, n) => n + 1);
                    IsWhole(host, path, got, mapA, mapB);
                }
            })
            .ToArray();

        for (var revision = 3; revision < 3 + Switches && !clients.Any(c => c.IsCompleted); revision++)
        {
            await host.SwitchAsync(revision, Document(revision % 2 == 1 ? 'a' : 'b', host.Reference));
            // What starts after the switch gets the new one.
            Assert.Equal($"{revision}", (await host.GetAsync(Json)).Revision);
        }
        Volatile.Write(ref over, true);
        await Task.WhenAll(clients);

        output.WriteLine($"{seen.GetValueOrDefault("200")} answers, {seen.GetValueOrDefault("503")} of 503.");
        Assert.True(seen.Keys.Count(k => k.StartsWith("revision", StringComparison.Ordinal)) > Switches / 2);
    }

    [Fact]
    public async Task A_silent_old_source_holds_up_neither_the_new_one_nor_its_own_closing()
    {
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        await using var host = await StartAsync(file => Document('a', file, deadline: 3), proxy.ConnectionString);
        var (direct, mapA) = (host.Reference + ".direct", (await host.GetAsync(Map)).Body);
        await File.WriteAllTextAsync(direct, TestDatabase.ConnectionString(), TestContext.Current.CancellationToken);
        proxy.FreezeWhenClientSends("switch_tests_a");
        var stuck = host.GetAsync(Map);
        await proxy.Frozen.WaitAsync(TestContext.Current.CancellationToken);

        await host.SwitchAsync(2, Document('b', direct));

        var clock = Stopwatch.StartNew();
        var got = await host.GetAsync(Map);
        Assert.Equal((200, "2"), (got.Status, got.Revision));
        Assert.NotEqual(mapA, got.Body);
        Assert.False(stuck.IsCompleted, $"The new map took {clock.Elapsed}, longer than the old source was silent.");
        Assert.Equal((503, host.First), ((await stuck).Status, (await stuck).Revision));
        Assert.Contains("\"ready\"", (await host.GetAsync("/health/ready")).Text, StringComparison.Ordinal);
        await host.All.UntilSettledAsync(TestContext.Current.CancellationToken);
        await UntilAsync(() => Task.FromResult(proxy.Live == 0), "the connections to the silent database are closed");
        Assert.Contains("\"ready\"", (await host.GetAsync("/health/ready")).Text, StringComparison.Ordinal);
    }

    /// <summary>The proxy counts the connections of this server alone; the database also has those of others.</summary>
    [Fact]
    public async Task The_connections_are_never_more_than_twice_the_limit_and_then_the_limit_again()
    {
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        await using var host = await StartAsync(file => Document('a', file), proxy.ConnectionString);
        await host.SwitchAsync(2, Document('b', host.Reference, slow: true));
        await host.All.UntilSettledAsync(TestContext.Current.CancellationToken);
        for (var revision = 3; revision < 6; revision++)
        {
            var old = Enumerable.Range(0, 2 * Limit).Select(_ => host.GetAsync(Slow)).ToArray();
            await UntilAsync(() => Task.FromResult(proxy.Live == Limit), "the old one uses all of its connections");
            await host.SwitchAsync(revision, Document('b', host.Reference, slow: true));
            var @new = Enumerable.Range(0, 2 * Limit).Select(_ => host.GetAsync(Slow)).ToArray();
            await host.All.UntilSettledAsync(TestContext.Current.CancellationToken);
            await UntilAsync(() => Task.FromResult(proxy.Live <= Limit), "the old connections are closed");
            Assert.All(await Task.WhenAll([.. old, .. @new]), got => Assert.Equal(200, got.Status));
        }

        Assert.InRange(proxy.Peak, Limit + 1, 2 * Limit);
    }

    [Fact]
    public async Task A_stop_during_the_closing_lets_the_old_request_end_and_closes_all_connections()
    {
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        var host = await StartAsync(file => Document('a', file), proxy.ConnectionString);
        await using (host)
        {
            await using var holder = await SwitchDatabase.LockAsync();
            var old = host.GetAsync(Json);
            await SwitchDatabase.UntilWaitingAsync(1);
            await host.SwitchAsync(2, Document('b', host.Reference));
            Assert.Equal("2", (await host.GetAsync(Json)).Revision);

            var stop = host.StopAsync();
            await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.False(stop.IsCompleted || old.IsCompleted);
            await holder.DisposeAsync();

            Assert.Equal(host.First, (await old).Revision);
            IsWhole(host, Json, await old, [], []);
            await stop.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(0, host.ExitCode);
        }
        await UntilAsync(() => Task.FromResult(proxy.Live == 0), "both have closed their connections");
    }
}
