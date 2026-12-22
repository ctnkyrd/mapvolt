using System.Collections.Concurrent;
using System.Text.Json;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Mapvolt.Protocols.Wfs.Tests.FeatureServer;
using static Mapvolt.Protocols.Wfs.Tests.Filters;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// A server with two configurations has a reader for each. A request uses the reader of the snapshot that it took, for its
/// boxes, its page and its count, also when another snapshot becomes active while it runs.
/// </summary>
public sealed class ReaderOfSnapshotTests
{
    private const string GeoJson = "&OUTPUTFORMAT=application/geo%2Bjson";

    // The table is in another system, so the reader has to move the box. Both axes are alike: their order is not tested here.
    private const string Bbox = "&BBOX=1,1,3,3,EPSG:4326";

    /// <summary>Two configurations: 3 rows and bounds a thousand times larger, 5 rows and bounds ten times larger.</summary>
    private sealed class Two : IAsyncDisposable
    {
        private readonly TestServer _server;

        public Two()
        {
            (Old.Rows, New.Rows) = (FakeFeatures.Numbered(3), FakeFeatures.Numbered(5));
            FeatureReader? old = null,
                @new = null;
            _server = TestServer.Start(features: snapshot =>
            {
                Asked.Enqueue(snapshot);
                return Refusal is { } refusal ? throw refusal
                    : snapshot.Revision == 1 ? old!
                    : @new!;
            });
            old = new FeatureReader(Old, new TestProjection(), _server.Budget, _server.Slots);
            @new = new FeatureReader(New, new TestProjection { Factor = 10 }, _server.Budget, _server.Slots);
            _server.Snapshots.Current = First;
        }

        public static Snapshot First { get; } = Document with { Revision = 1 };
        public static Snapshot Second { get; } = Document with { Revision = 2 };

        public FakeFeatures Old { get; } = new();
        public FakeFeatures New { get; } = new();
        public ConcurrentQueue<Snapshot> Asked { get; } = new();
        public MapvoltException? Refusal { get; set; }
        public FakeSnapshots Snapshots => _server.Snapshots;
        public TestServer Server => _server;

        /// <summary>The revision in the header, and how many features came or were counted.</summary>
        public async Task<(string Revision, int Features)> GetAsync(string more)
        {
            using var response = await _server.GetAsync(Get + GeoJson + more);
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.True(200 == (int)response.StatusCode, $"{(int)response.StatusCode} for {more}\n{body}");
            using var answer = JsonDocument.Parse(body);
            return (
                response.Headers.GetValues("Mapvolt-Revision").Single(),
                more.Contains("hits", StringComparison.Ordinal)
                    ? answer.RootElement.GetProperty("numberMatched").GetInt32()
                    : answer.RootElement.GetProperty("features").GetArrayLength()
            );
        }

        public ValueTask DisposeAsync() => _server.DisposeAsync();
    }

    private static Box? BoxOf(LayerQuery query) => query.Box ?? (query.Filter as InBox)?.Box;

    [Theory]
    [InlineData("&COUNT=10", QueryPurpose.Features)]
    [InlineData("&RESULTTYPE=hits", QueryPurpose.Count)]
    public async Task The_page_the_count_and_the_box_come_from_the_reader_of_the_snapshot(
        string more,
        QueryPurpose purpose
    )
    {
        await using var two = new Two();

        Assert.Equal(("1", 3), await two.GetAsync(more + Bbox));
        two.Snapshots.Current = Two.Second;
        Assert.Equal(("2", 5), await two.GetAsync(more + Bbox));

        var (old, @new) = (Assert.Single(two.Old.Queries), Assert.Single(two.New.Queries));
        Assert.Equal((purpose, purpose), (old.Purpose, @new.Purpose));
        Assert.Equal(new Box(1000, 1000, 3000, 3000), BoxOf(old));
        Assert.Equal(new Box(10, 10, 30, 30), BoxOf(@new));
    }

    [Fact]
    public async Task A_request_keeps_the_reader_of_its_snapshot_when_another_one_becomes_active()
    {
        await using var two = new Two();
        two.Snapshots.AfterRead = () => two.Snapshots.Current = Two.Second; // at once after the request took its own
        var (reads, goOn) = (new TaskCompletionSource(), new TaskCompletionSource());
        two.Old.BeforeRows = ct =>
        {
            reads.TrySetResult();
            return goOn.Task.WaitAsync(ct);
        };

        var waits = two.GetAsync("&COUNT=10" + Bbox);
        await reads.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(("2", 5), await two.GetAsync("&COUNT=10" + Bbox)); // it does not wait for the first
        goOn.SetResult();

        Assert.Equal(("1", 3), await waits);
        Assert.Equal([Two.First, Two.Second], two.Asked); // once each, although each has a box and a page
    }

    [Theory]
    [InlineData(TestServer.GetCapabilities, 200)]
    [InlineData(TestServer.DescribeFeatureType, 200)]
    [InlineData("SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:nope", 400)]
    public async Task Only_a_GetFeature_that_can_run_asks_for_a_reader(string query, int status)
    {
        await using var two = new Two();

        using var response = await two.Server.GetAsync(query);

        Assert.Equal(status, (int)response.StatusCode);
        Assert.Empty(two.Asked);
    }

    [Fact]
    public async Task A_configuration_that_is_closed_is_a_503_with_the_text_of_the_host()
    {
        const string Text = "The configuration changed while this request was waiting. Send it again.";
        await using var two = new Two();
        two.Refusal = new MapvoltException(ErrorKind.Busy, Text);

        var error = await two.Server.GetErrorAsync(Get, 503);

        Assert.StartsWith(Text, error.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(two.Server.Log.OfMapvolt, line => line.Level >= LogLevel.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_the_option_the_start_fails_if_the_services_have_no_reader(bool hasOption)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<ISnapshotProvider>(new FakeSnapshots());
        builder.Services.AddSingleton<IProjection>(new TestProjection());
        await using var app = builder.Build();
        var options = new WfsOptions
        {
            PublicAddress = (_, _) => TestServer.DefaultAddress,
            Features = hasOption ? _ => throw new InvalidOperationException("not at the start") : null,
        };

        var error = Record.Exception(() => app.MapWfs(options));

        Assert.Equal(!hasOption, error is InvalidOperationException);
        Assert.Contains(hasOption ? "" : nameof(FeatureReader), error?.Message ?? "", StringComparison.Ordinal);
    }
}
