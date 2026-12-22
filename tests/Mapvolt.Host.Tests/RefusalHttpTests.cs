using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Mapvolt.Core;
using Mapvolt.Engine;
using Mapvolt.Projection;
using Mapvolt.Protocols.Wfs;
using Mapvolt.Protocols.Wms;
using Mapvolt.Render;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A refused source over HTTP: the WMS and the WFS, the real renderer and reader of pages, and
/// <see cref="ObservedSources"/> in front of fake tables, wired as the host wires them. The tables of city never
/// answer, so a map or a page that reached them would wait for the deadline of 3 s.
/// </summary>
public sealed class RefusalHttpTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan AtOnce = TimeSpan.FromSeconds(1); // [target] of the contract

    private const string MapRefusal =
        "Layer lakes cannot be drawn now, so no map was drawn. Source city cannot be read at the moment. "
        + "Try again later, or ask without this layer.";

    /// <summary>What the WFS says today for a layer that cannot be read because its source did not answer.</summary>
    private const string PageRefusal =
        "Layer lakes cannot be read now. Source city cannot be read at the moment. Try again later.";

    private static string GetMap(string layers) =>
        $"/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS={layers}&STYLES=&CRS=EPSG:3857"
        + "&BBOX=3600000,4800000,3600256,4800256&WIDTH=64&HEIGHT=64&FORMAT=image/png";

    private static string GetFeature(string more = "") =>
        $"/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=lakes{more}";

    [Fact]
    public async Task A_map_of_a_refused_source_is_503_at_once_with_the_text_and_Retry_After_5()
    {
        await using var host = await MapHost.StartAsync();
        host.Refuse("city");

        var (answer, took) = await host.TimedAsync(GetMap("lakes"));

        Assert.True(took < AtOnce, $"The refusal took {took}.");
        Assert.Equal(503, answer.Status);
        Assert.Equal(["5"], answer.Values("Retry-After"));
        Assert.Equal(["no-store"], answer.Values("Cache-Control"));
        var report = XDocument.Parse(answer.Body).Root!;
        Assert.Equal("ServiceExceptionReport", report.Name.LocalName);
        Assert.Equal(MapRefusal, report.Elements().Single(e => e.Name.LocalName == "ServiceException").Value.Trim());
        Assert.Equal(0, host.ReadsOf("city"));
    }

    /// <summary>
    /// The refusal is in the read, so a layer out of scale, which reads nothing, is drawn; so is a map of another
    /// source.
    /// </summary>
    [Fact]
    public async Task While_a_source_is_refused_a_layer_out_of_scale_and_a_map_of_another_source_are_drawn()
    {
        await using var host = await MapHost.StartAsync();
        // The first map of a process also loads the code that draws. That is not the time to measure.
        Assert.Equal(200, (await host.GetAsync(GetMap("parks"))).Status);
        host.Refuse("city");

        foreach (var layers in new[] { "piers_close_up", "parks", "parks,piers_close_up" })
        {
            var (answer, took) = await host.TimedAsync(GetMap(layers));
            Assert.True(answer.Status == 200, $"{layers}: {answer}");
            Assert.Equal(["image/png"], answer.Values("Content-Type"));
            Assert.True(took < AtOnce, $"{layers} took {took}.");
        }
        Assert.Equal((0, 3), (host.ReadsOf("city"), host.ReadsOf("land")));
    }

    /// <summary>
    /// A page of a refused source says what the WFS says for a layer whose source did not answer at the last check:
    /// 503, <c>NoApplicableCode</c>, and the text of the WFS, not the one about maps.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("&RESULTTYPE=hits")]
    public async Task A_page_of_a_refused_source_is_503_at_once_with_the_text_of_the_WFS(string more)
    {
        await using var host = await MapHost.StartAsync();
        host.Refuse("city");

        var (answer, took) = await host.TimedAsync(GetFeature(more));

        Assert.True(took < AtOnce, $"The refusal took {took}.");
        Assert.Equal(503, answer.Status);
        Assert.Equal(["5"], answer.Values("Retry-After"));
        var exception = XDocument.Parse(answer.Body).Root!.Elements().Single(e => e.Name.LocalName == "Exception");
        Assert.Equal("NoApplicableCode", exception.Attribute("exceptionCode")?.Value);
        Assert.Equal(PageRefusal, exception.Elements().Single(e => e.Name.LocalName == "ExceptionText").Value);
        Assert.Equal(0, host.ReadsOf("city"));
    }

    /// <summary>Neither the protocols nor the busy report write a line for a refusal: no line per tile.</summary>
    [Fact]
    public async Task A_thousand_refused_maps_and_a_hundred_refused_pages_write_no_line()
    {
        await using var host = await MapHost.StartAsync();
        host.Refuse("city");
        Assert.Equal(503, (await host.GetAsync(GetMap("lakes"))).Status);
        Assert.Equal(0, host.ReadsOf("city")); // else every map below waits for the deadline
        var before = host.Log.Lines.Length;

        for (var i = 0; i < 1_000; i++)
        {
            Assert.Equal(503, (await host.GetAsync(GetMap("lakes"))).Status);
        }
        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(503, (await host.GetAsync(GetFeature())).Status);
        }

        var lines = host.Log.Lines[before..];
        Assert.True(lines.Length == 0, string.Join('\n', lines.Select(l => $"{l.Level} {l.Category}: {l.Text}")));
        Assert.Null(host.Budget.Load.TakeReport());
        Assert.Equal(0, host.ReadsOf("city"));
    }

    /// <summary>The WMS and the WFS of the host over fake tables: city never answers, land has no rows.</summary>
    private sealed class MapHost : IVectorSources, IAsyncDisposable
    {
        private const string Document = """
            version: 1
            limits: { deadline: 3s }
            sources:
              city: { type: postgis, connection: "env:LOOP_NOT_USED" }
              land: { type: postgis, connection: "env:LOOP_NOT_USED" }
            layers:
              lakes: { source: city, table: t.lakes }
              parks: { source: land, table: t.parks }
              piers_close_up: { source: city, table: t.piers, styles: { default: { rules: [
                { scale: { to: 100 }, fill: "#d02010" } ] } } }
            """;

        private static readonly ClosedFormProjection _projection = new();

        private readonly ConcurrentDictionary<string, int> _reads = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Table> _tables = new(StringComparer.Ordinal);
        private WebApplication? _app;
        private HttpClient? _client;

        public ServerState State { get; } = new();
        public MemoryBudget Budget { get; } = new();
        public CapturedLog Log { get; } = new();

        public int ReadsOf(string source) => _reads.GetValueOrDefault(source);

        public static async Task<MapHost> StartAsync()
        {
            var host = new MapHost();
            var parsed = Mapvolt.Config.ConfigurationDocument.Parse(Document);
            Assert.True(parsed.IsValid, "The document is refused:\n" + string.Join("\n", parsed.Errors));
            await using (var load = await LoadRig.StartAsync(Document, answer: Polygons))
            {
                host.State.Activate(load.State.Current!);
            }
            Assert.Equal(3, host.State.Current!.Layers.Count);

            var observed = new ObservedSources(host, host.State, TimeSpan.FromSeconds(1.5), TimeProvider.System);
            var slots = new CpuSlots();
            var builder = WebApplication.CreateSlimBuilder(
                new WebApplicationOptions { EnvironmentName = Environments.Production }
            );
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Logging.AddFilter("Microsoft", LogLevel.Warning).AddFilter("System", LogLevel.Warning);
            builder.Logging.AddProvider(host.Log);
            builder.Services.AddSingleton<ISnapshotProvider>(host.State);
            builder.Services.AddSingleton<IProjection>(_projection);
            builder.Services.AddSingleton<IMapRenderer>(
                new MapRenderer(observed, _projection, new SkiaRasterizer(), new PngEncoder(), host.Budget, slots)
            );
            builder.Services.AddSingleton(new FeatureReader(observed, _projection, host.Budget, slots));
            var app = builder.Build();
            app.MapWms(new WmsOptions { PictureSide = s => host.Budget.PictureSideFor(s.Server.Limits) });
            app.MapWfs(new WfsOptions { PublicAddress = PublicAddress.Of });
            await app.StartAsync(Ct);
            host._app = app;
            host._client = new HttpClient
            {
                BaseAddress = new Uri(app.Urls.Single()),
                Timeout = TimeSpan.FromSeconds(30),
            };
            return host;
        }

        public void Refuse(string source)
        {
            State.SourceSilent(source);
            Assert.True(State.Refuse(source));
        }

        public async Task<Answer> GetAsync(string target)
        {
            using var response = await _client!.GetAsync(target, Ct);
            return await Answer.OfAsync(response);
        }

        public async Task<(Answer Answer, TimeSpan Took)> TimedAsync(string target)
        {
            var watch = Stopwatch.StartNew();
            var answer = await GetAsync(target);
            return (answer, watch.Elapsed);
        }

        public IVectorSource Get(string name) => _tables.GetOrAdd(name, n => new Table(this, n));

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            if (_app is not null)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await _app.StopAsync(limit.Token);
                await _app.DisposeAsync();
            }
        }

        /// <summary>Polygons in <c>geom</c> with the key <c>id</c>, so that both services offer every layer.</summary>
        private static Task<LayerFacts> Polygons(LayerDefinition _)
        {
            var mercator = _projection.Resolve("EPSG:3857");
            return Task.FromResult(
                new LayerFacts(
                    mercator,
                    GeometryKind.Polygon,
                    ["id"],
                    true,
                    1000,
                    new Box(3600000, 4800000, 3600256, 4800256),
                    null,
                    [new AttributeColumn("id", AttributeType.Int64)],
                    [],
                    "geom"
                )
            );
        }

        private sealed class Table(MapHost host, string source) : IVectorSource
        {
            public ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct) =>
                throw new NotSupportedException("Nothing here asks a table for its facts.");

            public IAsyncEnumerable<RawChunk> ReadAsync(
                IReadOnlyList<LayerQuery> queries,
                IMemoryLease memory,
                CancellationToken ct
            )
            {
                host._reads.AddOrUpdate(source, 1, (_, n) => n + 1);
                return source == "city" ? SilentRig.Hangs(ct) : NoRows(queries.Count, ct);
            }

            public DecodeResult Decode(RawChunk chunk, IMemoryLease memory) => new(new SilentRig.EmptyBatch(), 0);

            public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) => default;

            /// <summary>For each layer its last chunk, without rows.</summary>
            private static async IAsyncEnumerable<RawChunk> NoRows(
                int layers,
                [EnumeratorCancellation] CancellationToken ct
            )
            {
                for (var layer = 0; layer < layers; layer++)
                {
                    await Task.Yield();
                    ct.ThrowIfCancellationRequested();
                    yield return new SilentRig.EmptyChunk(layer);
                }
            }
        }
    }
}
