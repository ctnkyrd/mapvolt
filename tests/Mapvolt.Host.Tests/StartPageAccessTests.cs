using System.Collections.Frozen;
using System.Text.RegularExpressions;
using Mapvolt.Core;
using Mapvolt.Projection;
using static Mapvolt.Host.Tests.AccessHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The start page and health show nothing of a hidden layer. The start page is always the public view, whoever asks,
/// and counts the visible layers only; <c>/health/ready</c> says only the state while clients exist. Without clients and
/// without keys both answer as before.
/// </summary>
public sealed partial class StartPageAccessTests
{
    private const string NeedsAKey = "Every layer of this server needs a key.";

    private static readonly Crs Mercator = new ClosedFormProjection().Resolve("EPSG:3857");

    private static (string, LayerRights)[] Only(string who, LayerRights what = LayerRights.All) => [(who, what)];

    private static CompiledLayer Public(string name, LayerRights what = LayerRights.All) =>
        Layer(name, Only(LayerDefinition.Public, what));

    private static CompiledLayer Hidden(string name) => Layer(name, Only(Planning));

    /// <summary>A snapshot of revision 12 with the client planning, the layers that can be drawn, and those that are off.</summary>
    private static Snapshot World(AccessHost host, CompiledLayer[] drawn, params CompiledLayer[] off) =>
        new(
            12,
            "digest-12",
            host.Initial.Server,
            [Mercator],
            [.. drawn],
            drawn.ToFrozenDictionary(l => l.Definition.Name)
        )
        {
            Unavailable =
            [
                .. off.Select(
                    (l, i) =>
                        new UnavailableLayer(
                            drawn.Length + i,
                            l.Definition,
                            l.Styles,
                            l.Extent,
                            "Source city cannot be read at the moment."
                        )
                ),
            ],
            Clients = new[] { Planning }.ToFrozenSet(StringComparer.Ordinal),
        };

    [GeneratedRegex("state: <strong>[a-z]+</strong>")]
    private static partial Regex State();

    private static async Task<string> PageAsync(AccessHost host, string? authorization = null)
    {
        var answer = await host.GetAsync("/", authorization);
        Assert.Equal(200, answer.Status);
        return answer.Body;
    }

    /// <summary>The page shown for one snapshot and for another, on the same host.</summary>
    private static async Task<(string, string)> PagesAsync(AccessHost host, Snapshot one, Snapshot other)
    {
        host.Activate(one);
        var first = await PageAsync(host);
        host.Activate(other);
        return (first, await PageAsync(host));
    }

    [Fact]
    public async Task With_clients_the_start_page_equals_that_of_a_server_with_only_its_public_layers()
    {
        await using var host = await StartAsync();
        var restricted = World(host, [Public("roads"), Hidden("parcels"), Public("lanes", LayerRights.Features)]);
        var open = World(host, [Public("roads"), Public("lanes", LayerRights.Features)]);

        var (seen, expected) = await PagesAsync(host, restricted, open);

        Assert.Equal(expected, seen);
        Assert.DoesNotContain("parcels", seen, StringComparison.Ordinal);
        Assert.Contains("<code>lanes</code>", seen, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_start_page_is_the_public_view_also_for_a_valid_key()
    {
        await using var host = await StartAsync();
        host.Activate(World(host, [Public("roads"), Hidden("parcels")]));

        var anonymous = await PageAsync(host);

        Assert.Equal(anonymous, await PageAsync(host, Bearer(host.PlanningKey)));
        Assert.Equal(anonymous, await PageAsync(host, Basic(host.PlanningKey)));
        Assert.DoesNotContain("parcels", anonymous, StringComparison.Ordinal);
    }

    /// <summary>The state may differ, because a hidden layer that is off makes the server degraded; nothing else may.</summary>
    [Fact]
    public async Task A_hidden_layer_that_is_off_is_neither_listed_nor_counted()
    {
        await using var host = await StartAsync();
        var restricted = World(host, [Public("roads")], Hidden("parcels"), Public("lakes"));
        var open = World(host, [Public("roads")], Public("lakes"));

        var (seen, expected) = await PagesAsync(host, restricted, open);

        Assert.Equal(State().Replace(expected, ""), State().Replace(seen, ""));
        Assert.Contains("lakes</code> (cannot be drawn now)", seen, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_nothing_visible_the_page_says_that_every_layer_needs_a_key_and_names_none()
    {
        await using var host = await StartAsync();
        var two = World(host, [Hidden("parcels"), Hidden("permits")]);
        var one = World(host, [Hidden("parcels")], Hidden("permits"));

        var (seen, other) = await PagesAsync(host, two, one);

        Assert.Contains(NeedsAKey, seen, StringComparison.Ordinal);
        Assert.DoesNotContain("parcels", seen, StringComparison.Ordinal);
        Assert.DoesNotContain("permits", seen, StringComparison.Ordinal);
        Assert.DoesNotContain("No layers yet", seen, StringComparison.Ordinal);
        Assert.Equal(State().Replace(other, ""), State().Replace(seen, ""));
    }

    [Fact]
    public async Task Without_clients_a_server_without_layers_or_with_all_layers_off_says_nothing_about_keys()
    {
        await using var host = await StartAsync(withKeys: false);
        Assert.Contains("No layers yet", await PageAsync(host), StringComparison.Ordinal);

        var off = World(host, [], Public("roads"), Public("parcels")) with { Clients = [] };
        host.Activate(off);
        var page = await PageAsync(host);

        Assert.DoesNotContain("key", page, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("roads</code> (cannot be drawn now)", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_clients_health_ready_says_only_the_state()
    {
        await using var host = await StartAsync();
        host.Activate(World(host, [Public("roads"), Hidden("parcels")]));
        Assert.Equal((200, """{"status":"ready"}"""), await HealthAsync(host, "/health/ready"));

        host.Activate(World(host, [Public("roads")], Hidden("parcels"), Public("lakes")));
        host.State.SourceFailed("city");

        foreach (var authorization in new[] { null, Bearer(host.PlanningKey), Bearer(host.UnknownKey) })
        {
            Assert.Equal((200, """{"status":"degraded"}"""), await HealthAsync(host, "/health/ready", authorization));
            Assert.Equal((200, """{"status":"live"}"""), await HealthAsync(host, "/health/live", authorization));
        }
        var head = await host.GetAsync("/health/ready", head: true);
        Assert.Equal((200, ""), (head.Status, head.Body));
        Assert.Equal(["21"], head.Values("Content-Length"));
    }

    [Fact]
    public async Task Without_clients_and_without_keys_the_start_page_and_health_answer_as_before()
    {
        await using var host = await StartAsync(withKeys: false);
        host.Activate(host.Open());

        var page = await host.GetAsync("/");
        Assert.Equal(200, page.Status);
        var body = page
            .Body.Replace($"127.0.0.1:{host.Port}", "127.0.0.1:PORT", StringComparison.Ordinal)
            .Replace($"Mapvolt {MapvoltHost.Version},", "Mapvolt VERSION,", StringComparison.Ordinal);
        Assert.Equal(OpenPage, body);
        Assert.Equal(
            OpenPageHeaders,
            page.Headers.Where(h => h.Key is not ("Date" or "Content-Length"))
                .OrderBy(h => h.Key, StringComparer.Ordinal)
                .Select(h => $"{h.Key}: {string.Join(" | ", h)}")
        );
        Assert.Equal(
            [
                System
                    .Text.Encoding.UTF8.GetByteCount(page.Body)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture),
            ],
            page.Values("Content-Length")
        );
        var head = await host.GetAsync("/", head: true);
        Assert.Equal((200, ""), (head.Status, head.Body));

        Assert.Equal((200, """{"status":"ready"}"""), await HealthAsync(host, "/health/ready"));
        host.Activate(World(host, [Public("roads")], Public("parcels")) with { Clients = [] });
        host.State.SourceFailed("city");
        Assert.Equal(
            (200, """{"status":"degraded","sources":["city"],"unavailable_layers":1}"""),
            await HealthAsync(host, "/health/ready")
        );
        Assert.Equal((200, """{"status":"live"}"""), await HealthAsync(host, "/health/live"));
    }

    private static async Task<(int, string)> HealthAsync(AccessHost host, string path, string? authorization = null)
    {
        var answer = await host.GetAsync(path, authorization);
        return (answer.Status, answer.Body);
    }

    /// <summary>The page of today for the snapshot <see cref="AccessHost.Open"/>, with the port and the version taken out.</summary>
    private const string OpenPage = """
        <!DOCTYPE html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>Mapvolt</title><style>body{font:16px/1.5 system-ui,sans-serif;max-width:46rem;margin:2rem auto;padding:0 1rem;color:#222}code,pre{font-family:ui-monospace,monospace;background:#f2f2f2;padding:.1rem .3rem}pre{padding:.7rem;overflow-x:auto}h1{font-size:1.6rem}h2{font-size:1.1rem;margin-top:1.6rem}</style></head><body><h1>Mapvolt</h1><p>Mapvolt VERSION, state: <strong>ready</strong>.</p><h2>Layers</h2><p>2 layers, revision 11.</p><ul><li><code>roads</code></li><li><code>parcels</code></li></ul><h2>Listening on</h2><ul><li><code>http://127.0.0.1:PORT</code></li></ul><h2>Capabilities</h2><p>WMS 1.3.0 and 1.1.1, for clients such as QGIS, OpenLayers and Leaflet:</p><ul><li><code>http://127.0.0.1:PORT/wms?SERVICE=WMS&amp;REQUEST=GetCapabilities</code></li></ul><p>WFS 2.0.0, for clients such as QGIS, GDAL and OpenLayers:</p><ul><li><code>http://127.0.0.1:PORT/wfs?SERVICE=WFS&amp;REQUEST=GetCapabilities</code></li></ul><h2>Health</h2><ul><li><code>/health/live</code></li><li><code>/health/ready</code></li></ul></body></html>
        """;

    private static readonly string[] OpenPageHeaders =
    [
        "Cache-Control: no-store",
        "Content-Security-Policy: default-src 'none'; style-src 'sha256-GgTI1U6nPqWuAIWkL+ERa4NULIN8PI3avTEpzenMP6I='; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
        "Content-Type: text/html; charset=utf-8",
        "Referrer-Policy: no-referrer",
        "X-Content-Type-Options: nosniff",
    ];
}
