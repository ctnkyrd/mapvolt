using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static Mapvolt.Host.Tests.WfsHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// <c>/wfs</c> keeps the rules of <c>/wms</c> in the started program: readiness, the log, the limits of the
/// request line and draining at shutdown.
/// </summary>
[Collection(WfsHostDatabase.Collection)]
public sealed class WfsHostRuleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task UntilAsync(Func<bool> done, string expectation)
    {
        var limit = DateTime.UtcNow.AddSeconds(10);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < limit, $"Not within 10 s: {expectation}");
            await Task.Delay(20, Ct);
        }
    }

    [Fact]
    public async Task Before_the_first_snapshot_wfs_answers_503_with_a_report_like_wms()
    {
        // Takes connections at the level of the system and never answers: the first round waits for its time limit.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        const string Variable = "MAPVOLT_SILENT_TEST_DB";
        var document = $$"""
            version: 1
            sources:
              silent: { type: postgis, connection: "env:{{Variable}}" }
            layers:
              roads: { source: silent, table: public.roads }
            """;
        var port = ((IPEndPoint)silent.LocalEndpoint).Port;
        var environment = new Dictionary<string, string> { [Variable] = $"Host=127.0.0.1;Port={port};Username=nobody" };
        await using var host = await HostProcess.StartAsync(document, environment, untilReady: false);

        foreach (
            var path in new[]
            {
                "/health/ready",
                Capabilities,
                Page("roads"),
                "/wms?SERVICE=WMS&REQUEST=GetCapabilities",
            }
        )
        {
            var (status, body, answer) = await GetAsync(host, path);
            using (answer)
            {
                Assert.True(status == 503, $"{status} for {path}\n{body}");
                if (path.StartsWith("/wfs", StringComparison.Ordinal))
                {
                    Assert.NotNull(answer.Headers.RetryAfter);
                    Assert.NotEmpty(Error(XElement.Parse(body)).Text);
                }
            }
        }
        using var ready = await host.Client.GetAsync("/health/ready", Ct); // still before the first snapshot
        Assert.Contains("starting", await ready.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_client_error_writes_no_line_and_a_server_error_one_line_with_its_id_and_nothing_of_the_request()
    {
        const string Schema = WfsHostDatabase.Schema;
        const string Secrets = "&note=QueryText4711&key=mvk1_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        await WfsHostDatabase.RunAsync(
            $"DROP TABLE IF EXISTS {Schema}.gone; CREATE TABLE {Schema}.gone (id integer PRIMARY KEY, note text, "
                + $"geom geometry(Point, 3857)); INSERT INTO {Schema}.gone VALUES (1, 'RowText4711', 'SRID=3857;POINT(1 1)')"
        );
        await using var host = await StartAsync(layers: $"  gone: {{ source: db, table: {Schema}.gone }}");
        // Ready comes a moment before its line, and the lines come through a pipe: wait for it, or it counts below.
        await UntilAsync(() => host.Output.Contains("The server is ready.", StringComparison.Ordinal), "ready line");
        var before = host.Output.Length;

        string[] clientErrors =
        [
            "/wfs?SERVICE=WFS&REQUEST=Nope",
            Page("nothing"),
            Page("roads", "&COUNT=x"),
            Page("roads", "&FILTER=%3Cbroken"),
            Page("roads", "&FILTER=" + new string('a', 33_000)),
        ];
        foreach (var path in clientErrors)
        {
            var (status, body, answer) = await GetAsync(host, path + Secrets);
            answer.Dispose();
            Assert.True(status == 400, $"{status} for {path}\n{body}");
        }
        await WfsHostDatabase.RunAsync($"DROP TABLE {Schema}.gone");
        var (failed, text, failure) = await GetAsync(host, Page("gone") + Secrets);
        failure.Dispose();
        var id = RequestId(Error(Xml(failed, text, 503, Page("gone"))).Text);
        Assert.NotNull(id);
        await UntilAsync(() => host.Output.Contains(id, StringComparison.Ordinal), $"a line with {id}");

        var lines = host.Output[before..].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Empty(lines.TakeWhile(line => !line.Contains(id, StringComparison.Ordinal))); // nothing of the 400s
        Assert.Single(lines, line => line.Contains(id, StringComparison.Ordinal));
        foreach (var secret in new[] { "QueryText4711", "mvk1_", "RowText4711", "TYPENAMES", "FILTER=" })
        {
            Assert.DoesNotContain(secret, host.Output, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The request line may have 40 KB, the query of the WFS 32 KB (section 13). Between the two the WFS answers with the
    /// limit and the length of FILTER, above them Kestrel with 414. Near the line either one, never a 500.
    /// </summary>
    [Fact]
    public async Task A_filter_near_the_limit_of_the_request_line_gets_our_text_or_the_status_of_kestrel()
    {
        await using var host = await StartAsync();
        var head = Page("roads", "&FILTER=");
        var open = Uri.EscapeDataString(
            "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\"><fes:PropertyIsEqualTo>"
                + "<fes:ValueReference>name</fes:ValueReference><fes:Literal>"
        );
        var close = Uri.EscapeDataString("</fes:Literal></fes:PropertyIsEqualTo></fes:Filter>");

        // The length of the target of the request line: "GET ", the target and " HTTP/1.1" make the line.
        foreach (
            var (length, expected) in new[]
            {
                (32_000, 200),
                (33_000, 400),
                (40_900, 400),
                (40_950, 0),
                (40_960, 414),
                (64_000, 414),
            }
        )
        {
            var filter = open + new string('a', length - head.Length - open.Length - close.Length) + close;
            var (status, body, answer) = await GetAsync(host, head + filter);
            answer.Dispose();
            Assert.True(
                status == expected || (expected == 0 && status is 400 or 414),
                $"{status} for a target of {length}\n{body}"
            );
            if (status == 200)
            {
                Assert.Equal("0", Xml(status, body, 200, head).Attribute("numberReturned")?.Value); // no road has that name
            }
            else if (status == 400)
            {
                var (_, locator, text) = Error(XElement.Parse(body));
                Assert.Equal("filter", locator, ignoreCase: true);
                Assert.Contains("32 KB", text, StringComparison.Ordinal);
                Assert.Contains(filter.Length.ToString(CultureInfo.InvariantCulture), text, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// A page is complete before its first byte. At shutdown the program lets it end, or cuts the connection, which a
    /// client sees against <c>Content-Length</c>. Without reading on, the client keeps the program waiting until it gives up.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_page_that_is_being_sent_at_shutdown_ends_complete_or_cut_and_never_short(bool readsOn)
    {
        await using var host = await StartAsync("limits: { deadline: 2s }");
        var path = Page("many", "&COUNT=10000");
        using var answer = await host.Client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{(int)answer.StatusCode} for {path}");
        await using var body = await answer.Content.ReadAsStreamAsync(Ct);
        using var received = new MemoryStream();
        var first = new byte[64 * 1024];
        received.Write(first, 0, await body.ReadAtLeastAsync(first, first.Length, throwOnEndOfStream: false, Ct));

        var stopping = host.StopAsync();
        await UntilAsync(
            () => host.Output.Contains("Application is shutting down", StringComparison.Ordinal),
            "shutdown"
        );
        if (!readsOn)
        {
            await stopping;
        }
        try
        {
            await body.CopyToAsync(received, Ct);
        }
        catch (IOException)
        {
            await stopping;
            return; // cut, and the client knows it
        }
        await stopping;

        Assert.Equal(answer.Content.Headers.ContentLength, received.Length);
        var page = XElement.Parse(Encoding.UTF8.GetString(received.ToArray()));
        Assert.Equal(
            (10_000, "10000"),
            (page.Elements(Wfs + "member").Count(), page.Attribute("numberReturned")?.Value)
        );
    }
}
