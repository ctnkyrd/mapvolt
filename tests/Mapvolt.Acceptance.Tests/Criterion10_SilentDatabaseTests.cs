using System.Diagnostics;
using System.Net;
using Mapvolt.Acceptance.Tests.Support;
using Mapvolt.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Mapvolt.Acceptance.Tests;

/// <summary>
/// Criterion 10, the deadline: a database that hangs. It does not refuse and it does not answer, so nothing but the
/// server itself can end the request. Afterwards the server must work again without a restart.
/// </summary>
[Trait("Criterion", "10")]
public sealed class Criterion10_SilentDatabaseTests(TestDatabase database, ITestOutputHelper output)
{
    private const int Deadline = 2;

    /// <summary>More than the connections that a source may have on any machine.</summary>
    private const int Many = 40;

    /// <summary>Connections per database, from section 6 of the design: twice the cores, between 8 and 32.</summary>
    private static readonly int _places = Math.Clamp(2 * Environment.ProcessorCount, 8, 32);

    /// <summary>The sentence of the deadline and nothing behind it. A request id would say that something failed inside.</summary>
    private const string Sentence = "The map was not finished within 2 seconds. Try again, or zoom in.";

    /// <summary>A new connection that gets no answer has the same time as the map, so either of the two may end first.</summary>
    private const string NoAnswer = "Source city, layer points: the database does not answer. Try again later.";

    /// <summary>Between the deadline and the answer: the moment a healthy database gets to stop, and a busy machine.</summary>
    private static readonly TimeSpan _margin = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The driver frees a connection that hangs at the latest after its two timeouts, which are the deadline plus 5 s
    /// and the deadline. After that the server must have all its places and all its memory again.
    /// </summary>
    private static readonly TimeSpan _recovery = TimeSpan.FromSeconds((2 * Deadline) + 5 + 6);

    private static readonly string _layers = """
          points: { source: city, table: mapvolt_acceptance.many_points, styles: { default: { rules: [
            { symbol: { shape: square, size: 4, fill: "#d02010" } } ] } } }
        """;

    /// <summary>10,000 points: several chunks of rows.</summary>
    private static readonly MapQuery _map = MapQuery.Of("points").Box(3600000, 4800000, 3610000, 4810000);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The query gets no answer, the answer stops in the middle of the rows, or only its last message is missing, which
    /// has 6 bytes (ReadyForQuery). Afterwards the database goes on where it stopped, or it restarts.
    /// </summary>
    [Theory]
    [InlineData("query", false)]
    [InlineData("query", true)]
    [InlineData("rows", false)]
    [InlineData("rows", true)]
    [InlineData("end", false)]
    [InlineData("end", true)]
    public async Task The_same_map_gives_503_in_time_and_a_picture_when_the_database_is_back(
        string moment,
        bool restart
    )
    {
        await using var relay = DatabaseRelay.Opened(database);
        await using var server = await StartAsync(relay);
        var budget = server.Services.GetRequiredService<IMemoryBudget>();
        var free = MemoryProbe.LargestLease(budget);
        var expected = await UntilAnsweredAsync(server); // a busy machine may need more than 2 s for the very first map
        Assert.Equal(expected, await UntilAnsweredAsync(server)); // now the connection is open and used, as all later ones
        var before = relay.Answered;
        Assert.Equal(expected, await UntilAnsweredAsync(server));
        var whole = relay.Answered - before;

        relay.Silence(
            moment switch
            {
                "query" => 0,
                "rows" => whole / 2,
                _ => whole - 6,
            }
        );
        var error = await AssertEndsInTimeAsync(server);
        Assert.Equal(Sentence, error.Text);
        // Again, on a new connection: the first request may have left something in the way.
        AssertOurWords(await AssertEndsInTimeAsync(server));
        if (restart)
        {
            await relay.CutAsync();
            relay.Open();
        }
        relay.Resume();

        Assert.Equal(expected, await UntilAnsweredAsync(server));
        await UntilAllMemoryIsBackAsync(budget, free);
    }

    /// <summary>
    /// With more requests than connections, each one ends in time, and no connection is lost: afterwards as many queries
    /// as before run at the same time.
    /// </summary>
    [Fact]
    public async Task Many_requests_end_in_time_and_take_no_connection_with_them()
    {
        await using var relay = DatabaseRelay.Opened(database);
        await using var server = await StartAsync(relay);
        var budget = server.Services.GetRequiredService<IMemoryBudget>();
        var free = MemoryProbe.LargestLease(budget);
        var expected = await UntilAnsweredAsync(server); // a busy machine may need more than 2 s for the very first map

        relay.Silence();
        var watch = Stopwatch.StartNew();
        var answers = await Task.WhenAll(
            Enumerable.Range(0, Many).Select(_ => server.Client.GetAsync(_map.ToString(), Ct))
        );

        output.WriteLine($"{Many} answers after {watch.Elapsed.TotalMilliseconds:0} ms");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(Deadline) + _margin, $"The last came after {watch.Elapsed}.");
        foreach (var answer in answers)
        {
            using (answer)
            {
                var error = await Wms.ReadErrorAsync(answer);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, error.Status);
                AssertOurWords(error);
            }
        }

        relay.Resume();
        Assert.Equal(expected, await UntilAnsweredAsync(server));
        await UntilAllMemoryIsBackAsync(budget, free);
        await UntilEveryConnectionWorksAsync(server);
    }

    private Task<TestServer> StartAsync(DatabaseRelay relay) =>
        TestServer.StartAsync(Documents.WithLayers(_layers, $"limits: {{ deadline: {Deadline}s }}", relay.Variable));

    private static void AssertOurWords(WmsError error) =>
        Assert.True(
            error.Text == Sentence
                || error.Text.StartsWith(NoAnswer, StringComparison.Ordinal)
                || error.Text.StartsWith("The server is busy", StringComparison.Ordinal), // no connection was free
            error.Text
        );

    private async Task<WmsError> AssertEndsInTimeAsync(TestServer server)
    {
        var watch = Stopwatch.StartNew();

        var error = await server.GetErrorAsync(_map);

        output.WriteLine($"{(int)error.Status} after {watch.Elapsed.TotalMilliseconds:0} ms: {error.Text}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.Status);
        Assert.Null(error.Code);
        Assert.NotNull(error.RetryAfter);
        Assert.InRange(watch.Elapsed.TotalSeconds, Deadline - 0.1, Deadline + _margin.TotalSeconds);
        return error;
    }

    /// <summary>503 means "not yet": the driver may still have to drop the connections that hung.</summary>
    private async Task<byte[]> UntilAnsweredAsync(TestServer server)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            using var answer = await server.Client.GetAsync(_map.ToString(), Ct);
            if (answer.StatusCode != HttpStatusCode.ServiceUnavailable)
            {
                output.WriteLine($"a map after {watch.Elapsed.TotalMilliseconds:0} ms");
                return await Wms.ReadMapAsync(answer);
            }
            Assert.True(watch.Elapsed < _recovery, $"No map after {watch.Elapsed}, although the database answers.");
            await Task.Delay(50, Ct);
        }
    }

    private static async Task UntilAllMemoryIsBackAsync(IMemoryBudget budget, long expected)
    {
        var watch = Stopwatch.StartNew();
        long free;
        while ((free = MemoryProbe.LargestLease(budget)) != expected)
        {
            Assert.True(watch.Elapsed < _recovery, $"{expected - free} bytes are still accounted for.");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>The table is locked, so every connection that gets a query keeps it and can be counted.</summary>
    private async Task UntilEveryConnectionWorksAsync(TestServer server)
    {
        var watch = Stopwatch.StartNew();
        long most = 0;
        while (most < _places)
        {
            Assert.True(watch.Elapsed < _recovery, $"Only {most} of {_places} connections work again.");
            await using var gate = await database.LockAsync("mapvolt_acceptance.many_points");
            var requests = Enumerable.Range(0, Many).Select(_ => server.Client.GetAsync(_map.ToString(), Ct)).ToArray();
            var all = Task.WhenAll(requests); // ends with the deadline, because the table stays locked
            while (!all.IsCompleted)
            {
                most = Math.Max(most, await gate.CountWaitingAsync());
                await Task.Delay(20, Ct);
            }
            foreach (var answer in await all)
            {
                answer.Dispose();
            }
        }
        Assert.Equal(_places, most); // and the limit of connections still holds
    }
}
