using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static Mapvolt.Host.Tests.WfsHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// <c>/wfs</c> served by the started program against PostGIS. Expected rows and columns come from PostgreSQL,
/// the rules from the specification (sections 1.2, 10 and 13), never from the server.
/// </summary>
[Collection(WfsHostDatabase.Collection)]
public sealed class WfsHostTests
{
    private const string Allowed = "https://app.example.org";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Section 13: the directives count, not their order.</summary>
    private static CacheControlHeaderValue Cache(string text) => CacheControlHeaderValue.Parse(text);

    private static Task<List<string>> RoadsAsync(string column) =>
        WfsHostDatabase.ReadAsync($"SELECT {column} FROM {WfsHostDatabase.Schema}.roads ORDER BY id");

    [Fact]
    public async Task Capabilities_list_the_layers_in_the_order_of_the_document()
    {
        await using var host = await StartAsync();

        var (status, body, answer) = await GetAsync(host, Capabilities);

        using (answer)
        {
            var root = Xml(status, body, 200, Capabilities);
            Assert.Equal((Wfs + "WFS_Capabilities", "2.0.0"), (root.Name, root.Attribute("version")?.Value));
            Assert.Equal(
                ["mapvolt:roads", "mapvolt:many"],
                root.Descendants(Wfs + "FeatureType").Select(type => type.Element(Wfs + "Name")!.Value)
            );
        }
    }

    [Fact]
    public async Task DescribeFeatureType_has_the_columns_of_the_table_in_their_order_and_the_geometry_last()
    {
        await using var host = await StartAsync();
        var columns = await WfsHostDatabase.ReadAsync(
            "SELECT column_name FROM information_schema.columns WHERE table_schema = "
                + $"'{WfsHostDatabase.Schema}' AND table_name = 'roads' AND udt_name <> 'geometry' ORDER BY ordinal_position"
        );
        Assert.Equal(["id", "name", "lanes"], columns); // what the types below are for

        var (status, body, answer) = await GetAsync(host, Describe("roads"));

        using (answer)
        {
            var schema = Xml(status, body, 200, Describe("roads"));
            Assert.Equal("application/gml+xml", answer.Content.Headers.ContentType?.MediaType);
            Assert.Equal(Cache("max-age=60"), answer.Headers.CacheControl); // a schema has no address
            Assert.Equal("roads", schema.Element(Xsd + "element")?.Attribute("name")?.Value);
            var elements = schema.Descendants(Xsd + "sequence").Single().Elements(Xsd + "element").ToList();
            Assert.Equal([.. columns, "geom"], elements.Select(e => e.Attribute("name")!.Value));
            // Section 10, Types: integer and smallint are int, text is string.
            Assert.Equal(
                ["int", "string", "int"],
                elements.Take(3).Select(e => e.Attribute("type")!.Value.Split(':')[^1])
            );
        }
    }

    [Fact]
    public async Task Pages_of_gml_follow_next_and_hold_every_row_of_postgresql_once()
    {
        await using var host = await StartAsync();
        var (ids, names) = (await RoadsAsync("id"), await RoadsAsync("name"));
        var expected = ids.Zip(names, (id, name) => $"roads.{id}={name}").ToList();

        var (seen, sizes) = (new List<string>(), new List<int>());
        string? path = Page("roads", "&COUNT=2");
        while (path is not null)
        {
            Assert.True(sizes.Count < 5, "next does not end");
            var (status, body, answer) = await GetAsync(host, path);
            using (answer)
            {
                var page = Xml(status, body, 200, path);
                Assert.Equal(Cache("no-store"), answer.Headers.CacheControl);
                var members = page.Elements(Wfs + "member").Select(m => m.Elements().Single()).ToList();
                Assert.Equal(
                    members.Count.ToString(CultureInfo.InvariantCulture),
                    page.Attribute("numberReturned")?.Value
                );
                seen.AddRange(
                    members.Select(m => $"{m.Attribute(Gml + "id")!.Value}={m.Element(Features + "name")!.Value}")
                );
                sizes.Add(members.Count);
                path = page.Attribute("next")?.Value is { } next ? new Uri(next).PathAndQuery : null;
            }
        }

        Assert.Equal([2, 2, 1], sizes);
        Assert.Equal(expected, seen.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_page_of_geojson_has_the_rows_of_postgresql_and_a_next_link()
    {
        await using var host = await StartAsync();
        var (ids, names) = (await RoadsAsync("id"), await RoadsAsync("name"));
        var path = Page("roads", "&OUTPUTFORMAT=application/geo%2Bjson&COUNT=3");

        var (status, body, answer) = await GetAsync(host, path);

        using (answer)
        {
            Assert.True(status == 200, $"{status} for {path}\n{body}");
            Assert.Equal("application/geo+json", answer.Content.Headers.ContentType?.MediaType);
            var root = JsonDocument.Parse(body).RootElement;
            var features = root.GetProperty("features").EnumerateArray().ToList();
            Assert.Equal(3, root.GetProperty("numberReturned").GetInt32());
            Assert.Equal(
                ids.Zip(names, (id, name) => $"roads.{id}={name}").Take(3),
                features
                    .Select(f => $"{f.GetProperty("id").GetString()}={f.GetProperty("properties").GetProperty("name")}")
                    .Order(StringComparer.Ordinal)
            );
            Assert.Contains(root.GetProperty("links").EnumerateArray(), link =>
                link.GetProperty("rel").GetString() == "next"
            );
        }
    }

    /// <summary>Section 1.2: <c>public_url</c>, otherwise the scheme and <c>Host</c> of the request.</summary>
    [Theory]
    [InlineData(null, "http://maps.internal.test:8080", "private, max-age=60")]
    [InlineData("https://maps.example.org/gis", "https://maps.example.org/gis", "max-age=60")]
    public async Task Every_address_that_wfs_writes_is_the_public_address(
        string? publicUrl,
        string address,
        string cache
    )
    {
        await using var host = await StartAsync(publicUrl is null ? "" : $"server: {{ public_url: \"{publicUrl}\" }}");
        const string Asked = "maps.internal.test:8080";

        var (status, body, answer) = await GetAsync(host, Capabilities, Asked);
        using (answer)
        {
            var hrefs = Xml(status, body, 200, Capabilities)
                .Descendants(Ows + "Get")
                .Select(g => g.Attribute(XLink + "href")!.Value);
            Assert.Equal(Cache(cache), answer.Headers.CacheControl);
            Assert.All(hrefs, href => Assert.Equal($"{address}/wfs?", href));
            Assert.NotEmpty(hrefs);
        }

        var second = Page("roads", "&COUNT=2&STARTINDEX=2");
        (status, body, answer) = await GetAsync(host, second, Asked);
        using (answer)
        {
            var page = Xml(status, body, 200, second);
            Assert.StartsWith($"{address}/wfs?", page.Attribute("next")!.Value, StringComparison.Ordinal);
            Assert.StartsWith($"{address}/wfs?", page.Attribute("previous")!.Value, StringComparison.Ordinal);
            var location = page.Attribute(
                XName.Get("schemaLocation", "http://www.w3.org/2001/XMLSchema-instance")
            )!.Value;
            Assert.Contains(
                $" {address}/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType&TYPENAMES=mapvolt:roads ",
                location,
                StringComparison.Ordinal
            );
        }

        var json = Page("roads", "&OUTPUTFORMAT=application/geo%2Bjson&COUNT=2");
        (status, body, answer) = await GetAsync(host, json, Asked);
        using (answer)
        {
            Assert.True(status == 200, $"{status} for {json}\n{body}");
            var links = JsonDocument.Parse(body).RootElement.GetProperty("links").EnumerateArray();
            Assert.All(links, link =>
                Assert.StartsWith($"{address}/wfs?", link.GetProperty("href").GetString(), StringComparison.Ordinal)
            );
        }

        (_, body, answer) = await GetAsync(host, "/", Asked);
        answer.Dispose();
        Assert.Matches(StartPageLink(address), body);
    }

    /// <summary>Proposed: the start page shows the address like the one of WMS, VERSION may be part of it.</summary>
    private static Regex StartPageLink(string address) =>
        new(
            $"<code>{Regex.Escape(address)}/wfs\\?SERVICE=WFS&amp;(VERSION=2\\.0\\.0&amp;)?REQUEST=GetCapabilities</code>"
        );

    /// <summary>The server applies <c>server.cors</c> to every route, <c>/wfs</c> included: a page, an error and HEAD.</summary>
    [Theory]
    [InlineData("GET", "page", 200)]
    [InlineData("GET", "error", 400)]
    [InlineData("HEAD", "capabilities", 200)]
    public async Task An_allowed_origin_may_read_what_wfs_answers_and_another_origin_may_not(
        string method,
        string what,
        int expected
    )
    {
        await using var host = await StartAsync($"server: {{ cors: [\"{Allowed}\"] }}");
        var path = what switch
        {
            "page" => Page("roads", "&COUNT=1"),
            "error" => Page("nothing"),
            _ => Capabilities,
        };

        foreach (var origin in new[] { Allowed, "https://evil.example" })
        {
            var (status, body, answer) = await GetAsync(host, path, origin: origin, method: new HttpMethod(method));
            using (answer)
            {
                Assert.True(status == expected, $"{status} for {method} {path} from {origin}\n{body}");
                // The WFS answered, not the framework: its XML, and for HEAD the length of it.
                Assert.True(answer.Content.Headers.ContentLength > 0, "The answer has no length.");
                if (method == "GET")
                {
                    var name = XElement.Parse(body).Name;
                    Assert.Equal(what == "error" ? Ows + "ExceptionReport" : Wfs + "FeatureCollection", name);
                }
                var granted = answer.Headers.TryGetValues("Access-Control-Allow-Origin", out var values)
                    ? values.Single()
                    : null;
                Assert.Equal(origin == Allowed ? Allowed : null, granted);
                Assert.Contains("Origin", answer.Headers.Vary);
            }
        }
    }

    [Fact]
    public async Task A_server_without_layers_answers_wfs_with_an_empty_service_and_names_it_on_the_start_page()
    {
        await using var host = await HostProcess.StartAsync("version: 1\n", new Dictionary<string, string>());

        var (status, body, answer) = await GetAsync(host, "/");
        answer.Dispose();
        Assert.Matches(StartPageLink($"http://127.0.0.1:{host.Port}"), body);

        (status, body, answer) = await GetAsync(host, Capabilities);
        answer.Dispose();
        var root = Xml(status, body, 200, Capabilities);
        Assert.Equal(Wfs + "WFS_Capabilities", root.Name);
        Assert.Empty(root.Descendants(Wfs + "FeatureType"));

        var describe = "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType";
        (status, body, answer) = await GetAsync(host, describe);
        answer.Dispose();
        Assert.Empty(Xml(status, body, 200, describe).Elements(Xsd + "element"));

        (status, body, answer) = await GetAsync(host, Page("roads"));
        answer.Dispose();
        var (code, locator, _) = Error(Xml(status, body, 400, Page("roads")));
        Assert.Equal("InvalidParameterValue", code);
        Assert.Equal("typenames", locator, ignoreCase: true);
    }
}
