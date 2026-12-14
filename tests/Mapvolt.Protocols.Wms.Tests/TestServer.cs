using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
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

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>The endpoint in a real Kestrel on a free port.</summary>
internal sealed class TestServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    public FakeSnapshots Snapshots { get; } = new();
    public FakeRenderer Renderer { get; } = new();
    public FakeProjection Projection { get; } = new();
    public LogLines Log { get; } = new();

    /// <summary>What the host answers when it is asked for the largest picture side of a snapshot.</summary>
    public Func<int> PictureSide { get; set; }

    /// <summary>Whom the host takes for the client: the name in a header that only these tests know.</summary>
    public const string ClientHeader = "Test-Client";
    public Func<HttpContext, string?> ClientOf { get; set; } =
        context => context.Request.Headers.TryGetValue(ClientHeader, out var name) ? name.ToString() : null;

    /// <summary>The routes of the module.</summary>
    public Endpoint[] Routes => [.. ((IEndpointRouteBuilder)_app).DataSources.SelectMany(source => source.Endpoints)];

    public HttpClient Client { get; }
    public Uri Address { get; }

    private TestServer(int pictureSide, SlowClientRule? slowClients)
    {
        PictureSide = () => pictureSide;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        // The .NET container images set ASPNETCORE_HTTP_PORTS. Beside an address it causes a warning in the log.
        builder.WebHost.UseSetting(WebHostDefaults.HttpPortsKey, "");
        if (slowClients is not null)
        {
            // The same rule for Kestrel as in the host, and small buffers in the system: what a client does not read
            // stops the server soon.
            builder.WebHost.ConfigureKestrel(kestrel =>
                kestrel.Limits.MinResponseDataRate = new MinDataRate(slowClients.BytesPerSecond, slowClients.Grace)
            );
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
        builder.Services.AddSingleton<IMapRenderer>(Renderer);
        builder.Services.AddSingleton<IProjection>(Projection);
        _app = builder.Build();
        _app.MapWms(
            new WmsOptions
            {
                PictureSide = _ => PictureSide(),
                SlowClients = slowClients ?? SlowClientRule.Default,
                Client = context => ClientOf(context),
            }
        );
        _app.Start();
        Address = new Uri(_app.Urls.Single());
        Client = new HttpClient { BaseAddress = Address };
    }

    public static TestServer Start(int pictureSide = 4096, SlowClientRule? slowClients = null) =>
        new(pictureSide, slowClients);

    public Task<HttpResponseMessage> GetAsync(string query) =>
        Client.GetAsync($"/wms?{query}", TestContext.Current.CancellationToken);

    /// <summary>With a Host header of the client's choice. Without a configured address it stands in the document.</summary>
    public async Task<HttpResponseMessage> AskAsync(
        string query,
        string? host = null,
        bool head = false,
        string? client = null
    )
    {
        using var request = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, $"/wms?{query}");
        request.Headers.Host = host;
        if (client is not null)
        {
            request.Headers.Add(ClientHeader, client);
        }
        return await Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>The Capabilities of a server that has only this snapshot.</summary>
    public static async Task<XDocument> DocumentOfAsync(Snapshot snapshot, string version, int pictureSide = 4096)
    {
        await using var server = Start(pictureSide);
        return await server.ReadCapabilitiesAsync(snapshot, version);
    }

    /// <summary>Compares the meaning of Cache-Control, not the order of its parts.</summary>
    public static void AssertCache(string? expected, HttpResponseMessage response) =>
        Assert.Equal(expected is null ? null : CacheControlHeaderValue.Parse(expected), response.Headers.CacheControl);

    /// <summary>Checks everything that all errors have in common and returns code and text.</summary>
    public async Task<(string? Code, string Text)> GetErrorAsync(string query, int status = 200)
    {
        using var response = await GetAsync(query);
        return await ReadErrorAsync(response, status);
    }

    public static async Task<(string? Code, string Text)> ReadErrorAsync(HttpResponseMessage response, int status)
    {
        var body = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal(body.Length, response.Content.Headers.ContentLength);
        Assert.Equal(status == 503, response.Headers.RetryAfter is not null);

        var document = XDocument.Load(new MemoryStream(body));
        var root = document.Root!;
        Assert.Equal("ServiceExceptionReport", root.Name.LocalName);
        // QGIS compares the whole header value, so there must be no charset behind it.
        var contentType = response.Content.Headers.GetValues("Content-Type").Single();
        if (root.Attribute("version")!.Value == "1.3.0")
        {
            Assert.Equal("text/xml", contentType);
            Assert.Equal("http://www.opengis.net/ogc", root.Name.NamespaceName);
            Assert.Null(document.DocumentType);
        }
        else
        {
            Assert.Equal("1.1.1", root.Attribute("version")!.Value);
            Assert.Equal("application/vnd.ogc.se_xml", contentType);
            Assert.Equal("", root.Name.NamespaceName);
            Assert.Equal("http://schemas.opengis.net/wms/1.1.1/exception_1_1_1.dtd", document.DocumentType!.SystemId);
        }
        var exception = Assert.Single(root.Elements());
        Assert.Equal(root.Name.Namespace + "ServiceException", exception.Name);
        return (exception.Attribute("code")?.Value, exception.Value);
    }

    public async Task<XDocument> GetCapabilitiesAsync(
        string query = "REQUEST=GetCapabilities",
        string contentType = "text/xml"
    )
    {
        using var response = await GetAsync(query);
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal(contentType, response.Content.Headers.GetValues("Content-Type").Single());
        return XDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>Sends the bytes as they are, for headers that HttpClient would refuse to send.</summary>
    public async Task<string> SendRawAsync(string request)
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = new TcpClient();
        await client.ConnectAsync(Address.Host, Address.Port, ct);
        await using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.Latin1.GetBytes(request), ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
    }
}
