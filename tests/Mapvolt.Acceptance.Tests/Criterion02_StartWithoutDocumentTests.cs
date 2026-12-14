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

        Assert.Contains(listen, error.Message, StringComparison.Ordinal);
        Assert.Contains("--listen", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_listen_option_without_a_value_is_refused()
    {
        var error = Assert.Throws<ArgumentException>(() => MapvoltHost.Build(["serve", "--listen"]));

        Assert.Contains("--listen needs a value", error.Message, StringComparison.Ordinal);
    }
}
