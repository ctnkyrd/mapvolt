using System.Net;
using System.Text.RegularExpressions;
using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>
/// Criterion 9: the table of codes in section 13. <see cref="Wms.ReadErrorAsync"/> checks for every answer that it is
/// XML, has <c>Cache-Control: no-store</c>, has a text, and shows nothing from inside the server. The tests here add
/// the status, the code, and the part of the text that says what to change.
/// </summary>
[Trait("Criterion", "9")]
public sealed class Criterion09_ErrorTests(TestDatabase database, Criterion09_ErrorTests.City city)
    : IClassFixture<Criterion09_ErrorTests.City>
{
    private static readonly string Layers = """
          compass:
            source: city
            table: mapvolt_acceptance.compass
            styles: { default: { rules: [ { fill: "#d02010" } ] } }
          gate:
            source: city
            table: mapvolt_acceptance.gate
            styles: { default: { rules: [ { fill: "#d02010" } ] } }
          features_only:
            source: city
            table: mapvolt_acceptance.compass
            services: [wfs]
        """;

    public sealed class City() : SharedServer(Documents.WithLayers(Layers, "limits: { picture_side: 1024 }"));

    /// <summary>A question every 5 s, and one that hangs ends at the latest after the deadline and 5 s more.</summary>
    private static readonly TimeSpan ReturnLimit = TimeSpan.FromSeconds(20);

    [Theory]
    [InlineData("VERSION")]
    [InlineData("LAYERS")]
    [InlineData("CRS")]
    [InlineData("BBOX")]
    [InlineData("WIDTH")]
    [InlineData("HEIGHT")]
    [InlineData("FORMAT")]
    public async Task A_required_parameter_that_is_missing_or_empty(string name)
    {
        await AssertErrorAsync(MapQuery.Of("compass").Without(name), "MissingParameterValue", name);
        await AssertErrorAsync(MapQuery.Of("compass").With(name, ""), "MissingParameterValue", name);
    }

    /// <summary>The name of the other version counts as missing, and the text says which one is expected.</summary>
    [Fact]
    public async Task The_name_of_the_coordinate_system_belongs_to_the_version()
    {
        await AssertErrorAsync(
            MapQuery.Of("compass").Without("CRS").With("SRS", "EPSG:3857"),
            "MissingParameterValue",
            "CRS"
        );
        await AssertErrorAsync(MapQuery.Of("compass").With("VERSION", "1.1.1"), "MissingParameterValue", "SRS");
    }

    [Theory]
    [InlineData("VERSION", "2.0.0", "1.3.0")]
    [InlineData("WIDTH", "wide", "WIDTH")]
    [InlineData("WIDTH", "0", "WIDTH")]
    [InlineData("HEIGHT", "-256", "HEIGHT")]
    [InlineData("HEIGHT", "99999999999999999999", "HEIGHT")]
    [InlineData("BBOX", "3600000,4800000,3600256", "BBOX")]
    [InlineData("BBOX", "3600000,4800000,3600256,north", "BBOX")]
    [InlineData("BBOX", "3600000,4800000,3600256,NaN", "BBOX")]
    [InlineData("BBOX", "3600000,4800000,3600256,1e999", "BBOX")]
    [InlineData("BBOX", "3600000,4800000,3600000,4800256", "BBOX")] // no area
    [InlineData("BBOX", "3600256,4800000,3600000,4800256", "BBOX")] // west and east exchanged
    [InlineData("BGCOLOR", "red", "BGCOLOR")]
    [InlineData("TRANSPARENT", "perhaps", "TRANSPARENT")]
    [InlineData("STYLES", "default,default", "STYLES")] // two styles for one layer
    public async Task A_value_that_cannot_be_read(string name, string value, string mentions)
    {
        await AssertErrorAsync(MapQuery.Of("compass").With(name, value), "InvalidParameterValue", mentions);
    }

    [Fact]
    public async Task Two_different_values_for_one_parameter()
    {
        await AssertErrorAsync(MapQuery.Of("compass").Add("WIDTH", "512"), "InvalidParameterValue", "WIDTH");
        await AssertErrorAsync(MapQuery.Of("compass").Add("width", "512"), "InvalidParameterValue", "WIDTH");
    }

    /// <summary>The limit itself is allowed, one more is not, and the text names the limit.</summary>
    [Fact]
    public async Task A_picture_above_the_limit()
    {
        var server = await city.GetAsync(database);

        var largest = await server.GetMapAsync(MapQuery.Of("compass").Size(1024, 1024));

        Assert.Equal((1024, 1024), (largest.Width, largest.Height));
        await AssertErrorAsync(MapQuery.Of("compass").Size(1025, 256), "InvalidParameterValue", "1024|1,024");
        await AssertErrorAsync(MapQuery.Of("compass").Size(256, 1025), "InvalidParameterValue", "1024|1,024");
    }

    [Fact]
    public async Task More_layers_than_the_limit()
    {
        var server = await city.GetAsync(database);

        var most = await server.GetMapAsync(MapQuery.Of([.. Enumerable.Repeat("compass", 50)]));

        Assert.Equal(Pixel.Of("#d02010"), most[60, 36]);
        await AssertErrorAsync(MapQuery.Of([.. Enumerable.Repeat("compass", 51)]), "InvalidParameterValue", "50");
    }

    [Theory]
    [InlineData("rivers", "rivers")]
    [InlineData("Compass", "Compass")] // names of layers do not ignore case
    [InlineData("compass,rivers", "rivers")]
    [InlineData("features_only", "features_only")] // published over WFS only
    [InlineData("<b>&\"ğ", "<b>&\"ğ")]
    public async Task An_unknown_layer(string layers, string mentions)
    {
        await AssertErrorAsync(MapQuery.Of(layers.Split(',')), "LayerNotDefined", mentions);
    }

    [Theory]
    [InlineData("night")]
    [InlineData("Default")]
    public async Task An_unknown_style(string style)
    {
        await AssertErrorAsync(MapQuery.Of("compass").With("STYLES", style), "StyleNotDefined", style);
    }

    [Theory]
    [InlineData("EPSG:5254")]
    [InlineData("EPSG:999999")]
    [InlineData("urn:ogc:def:crs:EPSG::3857")] // section 5: WMS takes EPSG:n only
    [InlineData("OGC:CRS84")]
    [InlineData("mercator")]
    public async Task A_coordinate_system_that_is_not_published(string crs)
    {
        Assert.Equal(["EPSG:3857", "EPSG:4326", "CRS:84"], await OfferedInsteadAsync("1.3.0", crs));
        Assert.Equal(["EPSG:3857", "EPSG:4326"], await OfferedInsteadAsync("1.1.1", crs));
    }

    /// <summary>Section 5: CRS:84 is a name of 1.3.0 only. The text names what 1.1.1 has, and not CRS:84 as a choice.</summary>
    [Fact]
    public async Task CRS_84_is_not_a_name_of_1_1_1()
    {
        Assert.Equal(["EPSG:3857", "EPSG:4326"], await OfferedInsteadAsync("1.1.1", "CRS:84"));
    }

    /// <summary>The systems that the text of the error names, in their order, without the one that was asked for.</summary>
    private async Task<IEnumerable<string>> OfferedInsteadAsync(string version, string crs)
    {
        var query = MapQuery.Of("compass");
        var error = await (await city.GetAsync(database)).GetErrorAsync(
            version == "1.1.1" ? query.AsVersion111().With("SRS", crs) : query.With("CRS", crs)
        );
        Assert.Equal(HttpStatusCode.OK, error.Status);
        Assert.Equal(version == "1.1.1" ? "InvalidSRS" : "InvalidCRS", error.Code);
        var names = Regex.Matches(error.Text, @"\b(EPSG|CRS):[0-9]+").Select(name => name.Value).ToList();
        names.Remove(crs); // once: the text repeats what was asked for
        return names;
    }

    [Theory]
    [InlineData("image/jpeg")]
    [InlineData("application/pdf")]
    public async Task A_format_other_than_png(string format)
    {
        await AssertErrorAsync(MapQuery.Of("compass").With("FORMAT", format), "InvalidFormat", "image/png");
    }

    [Theory]
    [InlineData("GetFeatureInfo")]
    [InlineData("GetLegendGraphic")]
    [InlineData("DropTable")]
    public async Task An_unknown_operation(string operation)
    {
        await AssertErrorAsync(MapQuery.Of("compass").With("REQUEST", operation), "OperationNotSupported", operation);
    }

    [Fact]
    public async Task A_missing_operation()
    {
        await AssertErrorAsync(MapQuery.Of("compass").Without("REQUEST"), "OperationNotSupported", "REQUEST");
    }

    /// <summary>Section 3 of the design: INIMAGE and BLANK would hide the text, so the answer is XML.</summary>
    [Theory]
    [InlineData("INIMAGE")]
    [InlineData("BLANK")]
    [InlineData("XML")]
    [InlineData("application/vnd.ogc.se_inimage")]
    public async Task The_form_of_errors_is_always_xml(string exceptions)
    {
        await AssertErrorAsync(MapQuery.Of("rivers").With("EXCEPTIONS", exceptions), "LayerNotDefined", "rivers");
    }

    /// <summary>The two versions have their own form of the document (WMS 1.3.0 annex E.3, WMS 1.1.1 annex A.3).</summary>
    [Theory]
    [InlineData("1.3.0", "http://www.opengis.net/ogc")]
    [InlineData("1.1.1", "")]
    public async Task The_report_has_the_form_of_the_version(string version, string space)
    {
        var server = await city.GetAsync(database);
        var query = MapQuery.Of("rivers");

        var text = await server.Client.GetStringAsync(
            (version == "1.1.1" ? query.AsVersion111() : query).ToString(),
            TestContext.Current.CancellationToken
        );

        var root = System.Xml.Linq.XDocument.Parse(text).Root!;
        Assert.Equal("ServiceExceptionReport", root.Name.LocalName);
        Assert.Equal(space, root.Name.NamespaceName);
        Assert.Equal(version, (string?)root.Attribute("version"));
    }

    /// <summary>Overload and database down: status 503 and no code. The text names the source, never its connection.</summary>
    [Fact]
    public async Task A_database_that_goes_away_gives_503_and_a_degraded_state_and_comes_back()
    {
        await using var relay = DatabaseRelay.Opened(database);
        await using var server = await TestServer.StartAsync(Documents.WithLayers(Layers, variable: relay.Variable));
        _ = await server.GetMapAsync(MapQuery.Of("compass"));

        await relay.CutAsync();
        // The first request finds a broken connection, the second one cannot open a new one. The driver has a message
        // of its own for each, and neither may reach the client.
        _ = await server.GetErrorAsync(MapQuery.Of("compass"));
        var error = await server.GetErrorAsync(MapQuery.Of("compass"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.Status);
        Assert.Null(error.Code);
        Assert.Contains("city", error.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(
            relay.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            error.Text,
            StringComparison.Ordinal
        );
        using (var ready = await server.Client.GetAsync("/health/ready", TestContext.Current.CancellationToken))
        {
            // Section 1.4: nobody shall restart a healthy server.
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
            Assert.Contains(
                "degraded",
                await ready.Content.ReadAsStringAsync(TestContext.Current.CancellationToken),
                StringComparison.Ordinal
            );
        }

        relay.Open();
        // If the server asked the source while it was away, its maps are refused until the next question.
        var map = await server.UntilMapAsync(MapQuery.Of("compass"), ReturnLimit);

        Assert.Equal(Pixel.Of("#d02010"), map[60, 36]);
    }

    /// <summary>Section 1.4, "Start": the server is ready and degraded, and it asks the database again every 5 s.</summary>
    [Fact]
    public async Task A_database_that_is_down_at_the_start_gives_503_for_its_maps_until_it_answers()
    {
        await using var relay = DatabaseRelay.Closed(database);
        await using var server = await TestServer.StartAsync(Documents.WithLayers(Layers, variable: relay.Variable));

        using (var live = await server.Client.GetAsync("/health/live", TestContext.Current.CancellationToken))
        using (var ready = await server.Client.GetAsync("/health/ready", TestContext.Current.CancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
            var state = await ready.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Contains("degraded", state, StringComparison.Ordinal);
            Wms.AssertNothingFromInside(state);
        }
        var error = await server.GetErrorAsync(MapQuery.Of("compass"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.Status);
        Assert.Null(error.Code);
        Assert.Contains("city", error.Text, StringComparison.Ordinal);

        relay.Open();
        await UntilStateIsAsync(server, "ready");

        var map = await server.GetMapAsync(MapQuery.Of("compass"));
        Assert.Equal(Pixel.Of("#d02010"), map[60, 36]);
    }

    private static async Task UntilStateIsAsync(TestServer server, string state)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        string body;
        while (!(body = await server.Client.GetStringAsync("/health/ready")).Contains($"\"{state}\""))
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"The state was not {state} after 30 s: {body}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    /// <param name="mentions">Parts of the text, separated by a bar; one of them must be there.</param>
    private async Task AssertErrorAsync(MapQuery query, string code, string mentions)
    {
        var server = await city.GetAsync(database);

        var error = await server.GetErrorAsync(query);

        Assert.Equal(HttpStatusCode.OK, error.Status);
        Assert.Equal(code, error.Code);
        Assert.True(
            mentions.Split('|').Any(part => error.Text.Contains(part, StringComparison.Ordinal)),
            $"The text does not mention '{mentions}': {error.Text}"
        );
    }
}
