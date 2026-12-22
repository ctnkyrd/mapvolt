using System.Diagnostics;
using System.Reflection;
using System.Xml.Linq;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>What an error says. The form of the answer is checked while it is read.</summary>
internal sealed record OwsError(string Code, string? Locator, string Text);

/// <summary>The endpoint in a real Kestrel on a free port.</summary>
internal sealed class TestServer : IAsyncDisposable
{
    public const string GetCapabilities = "SERVICE=WFS&REQUEST=GetCapabilities";
    public const string DescribeFeatureType = "SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType";
    public const string DefaultAddress = "https://maps.example.org/gis";

    private readonly WebApplication _app;
    private int _finished;

    public FakeSnapshots Snapshots { get; } = new();
    public FakeFeatures Source { get; } = new();
    public TestProjection Projection { get; } = new();
    public MemoryBudget Budget { get; } = new(1L << 30);
    public CpuSlots Slots { get; } = new(4);

    /// <summary>The id of each request, in the order they came.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> RequestIds { get; } = new();
    public LogLines Log { get; } = new();
    public HttpClient Client { get; }
    public Uri Address { get; }

    /// <summary>What the host does for the module: the public address of a request.</summary>
    public Func<HttpContext, ServerSettings, string> PublicAddress { get; set; } = (_, _) => DefaultAddress;

    /// <summary>Whom the host takes for the client: the name in a header that only these tests know.</summary>
    public const string ClientHeader = "Test-Client";

    /// <summary>What the host answers when the WFS asks who sends a request. Null: nobody.</summary>
    public Func<HttpContext, string?> ClientOf { get; set; } =
        context => context.Request.Headers.TryGetValue(ClientHeader, out var name) ? name.ToString() : null;

    /// <summary>False while the WFS has no option through which it asks the host for the client.</summary>
    public bool CanNameClients { get; }

    public Endpoint[] Routes => [.. ((IEndpointRouteBuilder)_app).DataSources.SelectMany(source => source.Endpoints)];

    /// <summary>Requests that the server is done with. A client has its answer a moment before.</summary>
    public int Finished => Volatile.Read(ref _finished);

    private TestServer(SlowClientRule? slowClients, MinDataRate? rateOfKestrel, Func<Snapshot, FeatureReader>? features)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        // The .NET container images set ASPNETCORE_HTTP_PORTS. Beside an address it causes a warning in the log.
        builder.WebHost.UseSetting(WebHostDefaults.HttpPortsKey, "");
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestLineSize = 40 * 1024; // as in the host
            kestrel.Limits.MinResponseDataRate = rateOfKestrel;
        });
        if (slowClients is not null)
        {
            // Small buffers in the system: what a client does not read stops the server soon.
            builder.WebHost.UseSockets(sockets =>
                sockets.CreateBoundListenSocket = endpoint =>
                {
                    var socket = SocketTransportOptions.CreateDefaultBoundListenSocket(endpoint);
                    socket.SendBufferSize = 32 * 1024;
                    return socket;
                }
            );
        }
        builder.Logging.ClearProviders().AddProvider(Log).SetMinimumLevel(LogLevel.Trace);
        builder.Services.AddSingleton<ISnapshotProvider>(Snapshots);
        if (features is null)
        {
            builder.Services.AddSingleton(new FeatureReader(Source, Projection, Budget, Slots));
        }
        builder.Services.AddSingleton<IProjection>(Projection);
        _app = builder.Build();
        _app.Use(
            async (context, next) =>
            {
                RequestIds.Enqueue(context.TraceIdentifier);
                try
                {
                    await next(context);
                }
                finally
                {
                    Interlocked.Increment(ref _finished);
                }
            }
        );
        var options = new WfsOptions
        {
            PublicAddress = (context, settings) => PublicAddress(context, settings),
            SlowClients = slowClients ?? SlowClientRule.Default,
            Features = features,
        };
        if (ClientOption() is { } client)
        {
            client.SetValue(options, new Func<HttpContext, string?>(context => ClientOf(context)));
            CanNameClients = true;
        }
        _app.MapWfs(options);
        _app.Start();
        Address = new Uri(_app.Urls.Single());
        Client = new HttpClient { BaseAddress = Address };
    }

    /// <param name="rateOfKestrel">The rule that Kestrel has by itself. Null: it never cuts a slow client.</param>
    /// <param name="features">The reader of each snapshot; the services then have none. Null: one reader for all.</param>
    public static TestServer Start(
        SlowClientRule? slowClients = null,
        MinDataRate? rateOfKestrel = null,
        Func<Snapshot, FeatureReader>? features = null
    ) => new(slowClients, rateOfKestrel, features);

    /// <summary>
    /// The option that names the client, as the WMS has it: public, given once, of this type. It is found by its name, so
    /// that these tests compile before the WFS has it. Null: there is none.
    /// </summary>
    public static PropertyInfo? ClientOption() =>
        typeof(WfsOptions).GetProperty("Client", BindingFlags.Public | BindingFlags.Instance) is { } option
        && option.PropertyType == typeof(Func<HttpContext, string?>)
        && option.SetMethod is { IsPublic: true }
            ? option
            : null;

    public Task<HttpResponseMessage> GetAsync(string query) => SendAsync(HttpMethod.Get, query);

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string query, string? host = null)
    {
        using var request = new HttpRequestMessage(method, $"/wfs?{query}");
        request.Headers.Host = host;
        return await Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>The text of a Capabilities document, after the checks that hold for each of them.</summary>
    public async Task<string> GetDocumentAsync(string query = GetCapabilities, string? host = null)
    {
        using var response = await SendAsync(HttpMethod.Get, query, host);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(200 == (int)response.StatusCode, $"{(int)response.StatusCode} for {query}\n{body}");
        Assert.Equal("text/xml", response.Content.Headers.GetValues("Content-Type").Single()); // OGC 06-121r3, 7.3.5
        return body;
    }

    /// <summary>The bytes of a schema as text, after the checks that hold for each of them.</summary>
    /// <param name="more">What stands after the name of the operation.</param>
    public async Task<string> GetSchemaAsync(string more = "", Snapshot? snapshot = null)
    {
        Snapshots.Current = snapshot ?? Snapshots.Current;
        using var response = await GetAsync(DescribeFeatureType + more);
        var body = Page.Text(await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        Assert.True(200 == (int)response.StatusCode, $"{(int)response.StatusCode} for {more}\n{body}");
        Assert.Equal("application/gml+xml; version=3.2", response.Content.Headers.GetValues("Content-Type").Single());
        Assert.Equal("max-age=60", response.Headers.GetValues("Cache-Control").Single()); // no address is inside
        return body;
    }

    /// <summary>The document as a tree, checked against the schemas of the standard.</summary>
    public async Task<XElement> GetCapabilitiesAsync(Snapshot? snapshot = null)
    {
        Snapshots.Current = snapshot ?? Snapshots.Current;
        return SchemaRules.Check(await GetDocumentAsync());
    }

    /// <summary>Checks everything that all errors have in common and returns what is special.</summary>
    public async Task<OwsError> GetErrorAsync(string query, int status = 400)
    {
        using var response = await GetAsync(query);
        return await ReadErrorAsync(response, status, query);
    }

    public static async Task<OwsError> ReadErrorAsync(HttpResponseMessage response, int status, string query = "")
    {
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(status == (int)response.StatusCode, $"{(int)response.StatusCode} for {query}\n{body}");
        Assert.Equal("application/xml", response.Content.Headers.GetValues("Content-Type").Single());
        Assert.NotNull(response.Content.Headers.ContentLength);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal(status == 503 ? "5" : null, response.Headers.RetryAfter?.ToString());

        // Clients search for this text instead of reading the XML.
        Assert.Contains("<ows:ExceptionReport", body, StringComparison.Ordinal);
        var report = SchemaRules.Check(body);
        Assert.Equal("2.0.0", report.Attribute("version")?.Value);
        var exception = Assert.Single(report.Elements());
        var text = Assert.Single(exception.Elements()).Value;
        Assert.NotEqual("", text.Trim());
        return new OwsError(exception.Attribute("exceptionCode")!.Value, exception.Attribute("locator")?.Value, text);
    }

    /// <summary>For what the server does after its answer. The time is only the limit for a broken server.</summary>
    public static async Task UntilAsync(Func<bool> done, string what)
    {
        var started = Stopwatch.GetTimestamp();
        while (!done())
        {
            Assert.True(Stopwatch.GetElapsedTime(started).TotalSeconds < 60, $"Not after 60 s: {what}");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>No block, slot, permit or query is left.</summary>
    public void AssertIdle()
    {
        Assert.Equal(0, Budget.BytesInUse);
        Assert.Equal(0, Budget.BytesHeld(MemoryShare.Features));
        Assert.Equal(0, Budget.LostBlocks);
        Assert.Equal(0, Slots.InUse);
        Assert.Equal(0, Slots.HeavyInUse);
        Assert.Equal(0, Source.OpenQueries);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
        Slots.Dispose();
    }
}
