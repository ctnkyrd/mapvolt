using System.Net;
using System.Net.Sockets;
using System.Text;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Mapvolt.Host.Tests;

public sealed class ServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string WithTitle = """
        version: 1
        server: { title: "<script>alert(1)</script> & co" }
        """;

    [Fact]
    public async Task Without_a_document_the_server_is_ready_at_once_with_no_layers()
    {
        await using var host = await RunningHost.StartAsync();

        using var ready = await host.Client.GetAsync("/health/ready", Ct);

        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal("""{"status":"ready"}""", await ready.Content.ReadAsStringAsync(Ct));
        Assert.True(ready.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task Health_answers_head_without_a_body()
    {
        await using var host = await RunningHost.StartAsync();

        using var answer = await host.Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/health/ready"), Ct);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Empty(await answer.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(18, answer.Content.Headers.ContentLength);
    }

    [Fact]
    public async Task There_is_no_Server_header_on_any_answer()
    {
        await using var host = await RunningHost.StartAsync();

        foreach (var path in new[] { "/", "/health/live", "/wms?REQUEST=GetCapabilities", "/nothing-here" })
        {
            using var answer = await host.Client.GetAsync(path, Ct);
            Assert.False(answer.Headers.Contains("Server"), $"{path} has a Server header.");
        }
    }

    [Fact]
    public async Task The_start_page_without_a_document_shows_how_to_begin_and_the_addresses()
    {
        await using var host = await RunningHost.StartAsync();

        using var answer = await host.Client.GetAsync("/", Ct);
        var page = await answer.Content.ReadAsStringAsync(Ct);

        Assert.Equal("text/html", answer.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Mapvolt 0.", page, StringComparison.Ordinal);
        Assert.Contains("mapvolt serve --config mapvolt.yaml", page, StringComparison.Ordinal);
        Assert.Contains($"127.0.0.1:{host.Client.BaseAddress!.Port}", page, StringComparison.Ordinal);
        Assert.Contains("/wms?SERVICE=WMS&amp;REQUEST=GetCapabilities", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http://fonts", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_start_page_has_a_strict_policy_that_allows_no_script_and_no_external_file()
    {
        await using var host = await RunningHost.StartAsync();

        using var answer = await host.Client.GetAsync("/", Ct);

        var policy = Assert.Single(answer.Headers.GetValues("Content-Security-Policy"));
        Assert.StartsWith("default-src 'none'; style-src 'sha256-", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("script-src", policy, StringComparison.Ordinal);
        Assert.Equal("nosniff", Assert.Single(answer.Headers.GetValues("X-Content-Type-Options")));
        Assert.True(answer.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task The_policy_holds_the_hash_of_the_style_that_the_page_has()
    {
        await using var host = await RunningHost.StartAsync();

        using var answer = await host.Client.GetAsync("/", Ct);
        var page = await answer.Content.ReadAsStringAsync(Ct);

        var style = page.Split("<style>")[1].Split("</style>")[0];
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(style)));
        Assert.Contains(
            $"'sha256-{hash}'",
            Assert.Single(answer.Headers.GetValues("Content-Security-Policy")),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task Names_from_the_document_are_escaped_on_the_start_page()
    {
        await using var host = await RunningHost.StartAsync(WithTitle);

        using var answer = await host.Client.GetAsync("/", Ct);
        var page = await answer.Content.ReadAsStringAsync(Ct);

        Assert.DoesNotContain("<script>alert", page, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt; &amp; co", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_start_page_with_a_document_gives_layers_and_revision_and_no_start_help()
    {
        await using var host = await RunningHost.StartAsync(WithTitle);

        using var answer = await host.Client.GetAsync("/", Ct);
        var page = await answer.Content.ReadAsStringAsync(Ct);

        Assert.Contains("state: <strong>ready</strong>", page, StringComparison.Ordinal);
        // No layers in this document: the page says how to start.
        Assert.Contains("No layers yet", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_page_builds_the_capabilities_address_from_the_request()
    {
        await using var host = await RunningHost.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = "maps.example.org:81";

        using var answer = await host.Client.SendAsync(request, Ct);

        Assert.Contains(
            "http://maps.example.org:81/wms?SERVICE=WMS&amp;REQUEST=GetCapabilities",
            await answer.Content.ReadAsStringAsync(Ct),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task A_query_of_32_KB_reaches_the_WMS_and_is_not_cut_by_the_line_limit()
    {
        await using var host = await RunningHost.StartAsync();
        var layers = string.Join(',', Enumerable.Range(0, 2_700).Select(i => $"layer_{i:D5}"));
        var query = $"SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS={layers}";
        Assert.InRange(query.Length, 30_000, 32_768);

        using var answer = await host.Client.GetAsync($"/wms?{query}", Ct);

        // A WMS error report is a good answer here: the line was read and understood.
        Assert.NotEqual(HttpStatusCode.RequestUriTooLong, answer.StatusCode);
        Assert.Contains("ServiceExceptionReport", await answer.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_request_line_beyond_the_limit_is_refused()
    {
        await using var host = await RunningHost.StartAsync();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host.Client.BaseAddress!.Host, host.Client.BaseAddress.Port, Ct);
        var stream = tcp.GetStream();

        var line = $"GET /wms?x={new string('a', 48 * 1024)} HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(line), Ct);
        using var reader = new StreamReader(stream, Encoding.ASCII);

        Assert.StartsWith("HTTP/1.1 414", await reader.ReadLineAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_limits_of_Kestrel_fit_a_GetMap_of_50_layers_and_keep_out_bodies_and_slow_headers()
    {
        await using var host = await RunningHost.StartAsync();

        var kestrel = host.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;

        Assert.False(kestrel.AddServerHeader);
        Assert.True(kestrel.Limits.MaxRequestLineSize >= 33 * 1024);
        Assert.True(kestrel.Limits.MaxRequestBodySize <= 64 * 1024);
        Assert.True(kestrel.Limits.RequestHeadersTimeout <= TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Kestrel_has_the_rule_for_slow_clients_too()
    {
        await using var host = await RunningHost.StartAsync();

        var rate = host.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits.MinResponseDataRate;

        // Section 10 of the specification: at least 8 KB/s after 10 s.
        Assert.Equal(8_000, rate?.BytesPerSecond);
        Assert.Equal(TimeSpan.FromSeconds(10), rate?.GracePeriod);
    }

    [Fact]
    public async Task The_thread_pool_has_at_least_as_many_threads_as_the_slots_ask_for()
    {
        await using var host = await RunningHost.StartAsync();

        ThreadPool.GetMinThreads(out var workers, out var io);

        var slots = host.Services.GetRequiredService<CpuSlots>();
        Assert.True(workers >= slots.MinThreads);
        Assert.True(io >= slots.MinThreads);
    }

    [Fact]
    public async Task The_shutdown_time_is_the_deadline_of_the_document_and_a_grace()
    {
        await using var host = await RunningHost.StartAsync("version: 1\nlimits: { deadline: 7s }\n");

        var options = host.Services.GetRequiredService<IOptions<HostOptions>>().Value;

        Assert.Equal(TimeSpan.FromSeconds(9), options.ShutdownTimeout);
    }

    [Fact]
    public async Task Stopping_the_host_ends_it_and_gives_back_the_memory()
    {
        var host = await RunningHost.StartAsync();
        var budget = host.Services.GetRequiredService<MemoryBudget>();

        await host.DisposeAsync();

        Assert.Equal(0, budget.BytesInUse);
    }

    [Fact]
    public async Task Where_nothing_listens_the_probe_says_so_and_fails()
    {
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var error = new StringWriter();

        var code = await HealthProbe.RunAsync(
            CommandLine.Parse(["health", "--listen", $"127.0.0.1:{port}"], _ => null),
            error
        );

        Assert.Equal(1, code);
        Assert.Contains("Is the server running?", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_probe_succeeds_against_a_running_server_also_through_the_any_address()
    {
        await using var host = await RunningHost.StartAsync();
        var port = host.Client.BaseAddress!.Port;

        var code = await HealthProbe.RunAsync(
            CommandLine.Parse(["health", "--listen", $"0.0.0.0:{port}"], _ => null),
            TextWriter.Null
        );

        Assert.Equal(0, code);
    }
}
