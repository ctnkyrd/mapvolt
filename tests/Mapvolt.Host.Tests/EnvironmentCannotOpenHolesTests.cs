using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Mapvolt.Host.Tests;

/// <summary>
/// Variables of the environment that the framework reads must not open a hole that the document closes
/// (authentication plan, part H0). Each case starts the program in its own process.
/// </summary>
public sealed class EnvironmentCannotOpenHolesTests
{
    private const string Document = """
        version: 1
        server: { trusted_proxies: [10.0.0.0/8] }
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_forged_forwarded_header_changes_no_address_even_when_the_framework_feature_is_asked_for()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The process is stopped with a signal.");
        await using var host = await HostProcess.StartAsync(
            Document,
            new Dictionary<string, string> { ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true" }
        );

        foreach (var path in new[] { "/wms?SERVICE=WMS&REQUEST=GetCapabilities", "/" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("X-Forwarded-For", "10.0.0.1");
            request.Headers.Add("X-Forwarded-Host", "evil.example");
            request.Headers.Add("X-Forwarded-Proto", "https");
            using var answer = await host.Client.SendAsync(request, Ct);
            var body = await answer.Content.ReadAsStringAsync(Ct);

            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.DoesNotContain("evil.example", body, StringComparison.Ordinal);
            Assert.Contains($"127.0.0.1:{host.Port}", body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task No_log_variable_writes_a_query_a_header_or_a_broken_request_line_and_start_and_stop_stay()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The process is stopped with a signal.");
        var environment = new Dictionary<string, string>
        {
            ["Logging__LogLevel__Default"] = "Trace",
            ["Logging__LogLevel__Microsoft"] = "Trace",
            ["Logging__LogLevel__Microsoft.AspNetCore"] = "Trace",
            ["Logging__LogLevel__Microsoft.AspNetCore.Hosting.Diagnostics"] = "Trace",
            ["Logging__LogLevel__Microsoft.AspNetCore.Routing"] = "Trace",
            ["Logging__LogLevel__Microsoft.AspNetCore.Server.Kestrel"] = "Trace",
            ["Logging__LogLevel__Microsoft.AspNetCore.Server.Kestrel.BadRequests"] = "Trace",
            ["Logging__LogLevel__System"] = "Trace",
            ["Logging__Mapvolt.Host.LineLoggerProvider__LogLevel__Default"] = "Trace",
            ["Logging__Mapvolt.Host.LineLoggerProvider__LogLevel__Microsoft.AspNetCore"] = "Trace",
            ["Logging__LineLoggerProvider__LogLevel__Default"] = "Trace",
        };
        await using var host = await HostProcess.StartAsync(Document, environment);

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/wms?SERVICE=WMS&REQUEST=GetCapabilities&x=QUERYMARK"
        );
        request.Headers.Add("X-Probe", "HEADERMARK");
        using var answer = await host.Client.SendAsync(request, Ct);
        _ = await host.SendRawAsync("GET /?BROKENMARK\r\n\r\n", Ct);
        _ = await host.SendRawAsync("GET / HTTP/BROKENMARK\r\nHost: x\r\n\r\n", Ct);
        _ = await host.SendRawAsync("GET /BROKENMARK\u0000 HTTP/1.1\r\nHost: x\r\n\r\n", Ct);
        _ = await host.SendRawAsync("GET / HTTP/1.1\r\nHost: x\r\nBROKENMARK\r\n\r\n", Ct);
        var output = await host.StopAsync();

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        foreach (var mark in new[] { "QUERYMARK", "HEADERMARK", "BROKENMARK" })
        {
            Assert.DoesNotContain(mark, output, StringComparison.Ordinal);
        }
        Assert.Contains("Now listening on", output, StringComparison.Ordinal);
        Assert.Contains("Application is shutting down", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// In Development the framework answers an unhandled exception with a page that holds the stack trace, the query
    /// and every header. No request from outside makes a handler fail without a hook in the product, so the test
    /// asks what the program reports: the name decides which pages and middleware the framework adds.
    /// </summary>
    [Fact]
    public async Task The_environment_is_Production_whatever_the_variables_say()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The process is stopped with a signal.");
        await using var host = await HostProcess.StartAsync(
            Document,
            new Dictionary<string, string>
            {
                ["ASPNETCORE_ENVIRONMENT"] = "Development",
                ["DOTNET_ENVIRONMENT"] = "Development",
            }
        );

        foreach (var path in new[] { "/health/live", "/health/ready", "/" })
        {
            using var answer = await host.Client.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        }
        var output = await host.StopAsync();

        Assert.Contains("Hosting environment: Production", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Development", output, StringComparison.Ordinal);
    }

    /// <summary>
    /// Without a login the address is the only guard of a server, so nothing but <c>--listen</c> may choose it. The
    /// protocols and the names of hosts are the other two settings that made a healthy server refuse its clients.
    /// </summary>
    [Fact]
    public async Task Only_the_command_line_chooses_the_address()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The process is stopped with a signal.");
        var foreign = FreePort();
        await using var host = await HostProcess.StartAsync(
            Document,
            new Dictionary<string, string>
            {
                ["Kestrel__Endpoints__Other__Url"] = $"http://127.0.0.1:{foreign}",
                ["ASPNETCORE_Kestrel__Endpoints__Other__Url"] = $"http://127.0.0.1:{foreign}",
                ["ASPNETCORE_URLS"] = $"http://127.0.0.1:{foreign}",
                ["ASPNETCORE_HTTP_PORTS"] = $"{foreign}",
                ["Kestrel__EndpointDefaults__Protocols"] = "Http2",
                ["AllowedHosts"] = "somebody.example",
            }
        );

        Assert.NotEqual(foreign, host.Port);
        using (var other = new TcpClient())
        {
            await Assert.ThrowsAsync<SocketException>(async () => await other.ConnectAsync("127.0.0.1", foreign, Ct));
        }
        using var answer = await host.Client.GetAsync("/health/live", Ct);
        var output = await host.StopAsync();

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Single(output.Split('\n'), line => line.Contains("Now listening on", StringComparison.Ordinal));
    }

    /// <summary>
    /// The same for a file <c>appsettings.json</c> beside the program, which the framework would read and watch: no
    /// source is left that reads a file or a variable.
    /// </summary>
    [Fact]
    public async Task The_framework_reads_no_settings_from_files_or_variables()
    {
        await using var app = MapvoltHost.Build(["serve", "--listen", "127.0.0.1:0"]);

        var settings = (IConfigurationRoot)app.Services.GetRequiredService<IConfiguration>();

        Assert.NotEmpty(settings.Providers);
        Assert.All(settings.Providers, provider => Assert.IsType<MemoryConfigurationProvider>(provider));
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
