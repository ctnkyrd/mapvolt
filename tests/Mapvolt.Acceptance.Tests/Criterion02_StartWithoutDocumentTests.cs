using System.Net;
using System.Xml.Linq;
using Mapvolt.Acceptance.Tests.Support;
using Mapvolt.Host;

namespace Mapvolt.Acceptance.Tests;

/// <summary>Criterion 2: <c>mapvolt serve</c> without a document starts with no layers.</summary>
[Trait("Criterion", "2")]
public sealed class Criterion02_StartWithoutDocumentTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private TestServer _server = null!;

    public async ValueTask InitializeAsync() => _server = await TestServer.StartAsync(null, waitUntilReady: false);

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task Health_answers_200_and_is_not_stored(string path)
    {
        using var answer = await _server.Client.GetAsync(path, Ct);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.True(answer.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task Capabilities_are_well_formed_and_list_no_layer()
    {
        using var answer = await _server.Client.GetAsync("/wms?SERVICE=WMS&REQUEST=GetCapabilities", Ct);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var root = XDocument.Parse(await answer.Content.ReadAsStringAsync(Ct)).Root!;
        Assert.Equal(Wms.Namespace + "WMS_Capabilities", root.Name);
        Assert.Empty(root.Descendants(Wms.Namespace + "Layer").Elements(Wms.Namespace + "Name"));
    }

    /// <summary>Without layers the box of each system is the whole of it. CRS:84 is not a name of 1.1.1.</summary>
    [Theory]
    [InlineData("1.3.0", "CRS", "EPSG:4326 -90 -180 90 180", "CRS:84 -180 -90 180 90")]
    [InlineData("1.1.1", "SRS", "EPSG:4326 -180 -90 180 90")]
    public async Task Capabilities_offer_the_same_systems_as_with_layers(
        string version,
        string name,
        params string[] boxes
    )
    {
        var path = $"/wms?SERVICE=WMS&VERSION={version}&REQUEST=GetCapabilities";
        using var answer = await _server.Client.GetAsync(path, Ct);

        var root = (await Wms.ReadDocumentAsync(answer)).Descendants().Single(e => e.Name.LocalName == "Layer");
        var systems = root.Elements().Where(e => e.Name.LocalName == name).Select(e => e.Value);
        Assert.Equal(["EPSG:3857", .. boxes.Select(box => box.Split(' ')[0])], systems);
        string[] parts = [name, "minx", "miny", "maxx", "maxy"];
        var written = root.Elements()
            .Where(e => e.Name.LocalName == "BoundingBox")
            .Select(box => string.Join(' ', parts.Select(part => (string?)box.Attribute(part))));
        Assert.Equal(boxes, written.Skip(1));
    }

    [Fact]
    public async Task A_map_of_any_layer_says_that_the_layer_is_unknown()
    {
        var error = await _server.GetErrorAsync(MapQuery.Of("parcels"));

        Assert.Equal("LayerNotDefined", error.Code);
    }

    /// <summary>Section 1.4: the page says which address is open and where the Capabilities are.</summary>
    [Fact]
    public async Task The_start_page_is_readable_and_shows_the_address_and_the_capabilities()
    {
        using var answer = await _server.Client.GetAsync("/", Ct);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal("text/html", answer.Content.Headers.ContentType?.MediaType);
        var page = await answer.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Mapvolt", page, StringComparison.Ordinal);
        Assert.Contains($"127.0.0.1:{_server.Port}", page, StringComparison.Ordinal);
        Assert.Contains("GetCapabilities", page, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("8080")]
    [InlineData(":8080")]
    [InlineData("127.0.0.1:")]
    [InlineData("127.0.0.1:65536")]
    [InlineData("127.0.0.1:-1")]
    [InlineData("a b:80")]
    public void A_listen_address_that_is_not_host_and_port_is_refused_with_a_text_that_says_what_to_change(
        string listen
    )
    {
        var error = Assert.Throws<ArgumentException>(() => MapvoltHost.Build(["serve", "--listen", listen]));

        // The value is not shown, because a connection with its password may stand in the wrong place.
        Assert.Equal(
            "The value of --listen is not host:port with a port from 0 to 65535. It is not shown, because it may hold a "
                + "password. Write it without http://, for example --listen 127.0.0.1:8080 or --listen 0.0.0.0:8080.",
            error.Message
        );
    }

    [Fact]
    public void A_listen_option_without_a_value_is_refused()
    {
        var error = Assert.Throws<ArgumentException>(() => MapvoltHost.Build(["serve", "--listen"]));

        Assert.Contains("--listen needs a value", error.Message, StringComparison.Ordinal);
    }
}
