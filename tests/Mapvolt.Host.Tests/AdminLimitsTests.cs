using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using static Mapvolt.Host.Tests.StartTexts;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The server for the commands is separate from the one for maps: no address leads to it, and whoever may use it cannot
/// stop the server with it.
/// </summary>
[Trait("Package", "Admin")]
public sealed class AdminLimitsTests : IDisposable
{
    private const string Start = "GET /v1/status HTTP/1.1\r\nHost: mapvolt\r\n";
    private const string Ask = Start + "Connection: close\r\n\r\n";

    private readonly AdminRig _rig = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _rig.Dispose();

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>
    /// The framework opens an address of its own where none is set, and reads some from the environment. The table of the
    /// system shows every open port of the process.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task No_other_port_is_open_with_and_without_a_socket(bool hasSocket)
    {
        _rig.Folder.ApplyMany("one");
        if (!hasSocket)
        {
            _rig.Folder.Write("admin", "in the way");
        }
        await using var host = await _rig.ServeAsync(
            new Dictionary<string, string>
            {
                ["ASPNETCORE_URLS"] = $"http://127.0.0.1:{FreePort()}",
                ["DOTNET_URLS"] = $"http://127.0.0.1:{FreePort()}",
                ["ASPNETCORE_HTTP_PORTS"] = $"{FreePort()}",
                ["Kestrel__Endpoints__X__Url"] = $"http://127.0.0.1:{FreePort()}",
            }
        );

        var table = await _rig.RunAsync("lsof", ["-nP", "-a", "-p", $"{host.Id}", "-iTCP", "-sTCP:LISTEN", "-Fn"]);

        Assert.Equal([$"n127.0.0.1:{host.Port}"], table.Text.Split('\n').Where(l => l.StartsWith('n')));
        Assert.Equal(hasSocket, !host.Output.Contains("Commands cannot reach", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Nothing_of_the_commands_is_on_the_public_address_or_in_the_log()
    {
        _rig.Folder.ApplyMany("one");
        await using var host = await _rig.ServeAsync();
        var before = host.Output;
        foreach (var path in new[] { "/v1/status", "/v1/revisions", "/v1/revisions/active", "/v1/revisions/1" })
        {
            Assert.Equal(404, (await GetAsync(host.Client, path)).Status);
            var asked = await host.SendRawAsync(
                $"GET {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n",
                Ct
            );
            Assert.StartsWith("HTTP/1.1 404", asked, StringComparison.Ordinal);
        }
        foreach (var path in new[] { "/", AccessHost.WmsCapabilities, AccessHost.WfsCapabilities, "/health/ready" })
        {
            Assert.DoesNotContain(_rig.Data, (await GetAsync(host.Client, path)).Text, StringComparison.Ordinal);
        }

        await _rig.AnswerAsync("status");
        await _rig.AnswerAsync("history");
        await _rig.FailsAsync("show", "77");
        Assert.StartsWith(
            "HTTP/1.1 404",
            await _rig.SendAsync(Ask.Replace("status", "ASKED")),
            StringComparison.Ordinal
        );
        _ = await _rig.SendAsync("BROKEN\r\n\r\n");

        Assert.Equal(before, host.Output);
    }

    [Fact]
    public async Task Every_answer_says_the_version_and_an_error_is_json()
    {
        _rig.Folder.ApplyMany("one");
        await using var host = await _rig.ServeAsync();
        using var http = _rig.Http();
        foreach (
            var (path, status) in new[]
            {
                ("status", 200),
                ("revisions", 200),
                ("revisions/1", 200),
                ("revisions/7", 404),
                ("x", 404),
            }
        )
        {
            using var answer = await http.GetAsync("/v1/" + path, Ct);

            Assert.Equal(
                (status, MapvoltHost.Version),
                ((int)answer.StatusCode, answer.Headers.GetValues("Mapvolt-Version").Single())
            );
            Assert.Equal(
                path == "revisions/1" ? "application/yaml" : "application/json",
                answer.Content.Headers.ContentType?.MediaType
            );
            if (status != 200)
            {
                using var json = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(Ct));
                Assert.NotEqual("", json.RootElement.GetProperty("error").GetString());
            }
        }
    }

    [Fact]
    public async Task What_is_too_large_is_refused_and_the_server_goes_on()
    {
        await using var host = await _rig.ServeAsync();
        var large = new string('a', 9 * 1024);

        await RefusesAsync(414, Ask.Replace("status", "status?" + large));
        await RefusesAsync(431, $"{Start}X: {large}\r\n\r\n");
        await RefusesAsync(413, $"{Start}Connection: close\r\nContent-Length: 1\r\n\r\na");
        await RefusesAsync(413, $"{Start}Connection: close\r\nTransfer-Encoding: chunked\r\n\r\n1\r\na\r\n0\r\n\r\n");
        await RefusesAsync(200, Ask);

        async Task RefusesAsync(int status, string request) =>
            Assert.StartsWith($"HTTP/1.1 {status} ", await _rig.SendAsync(request), StringComparison.Ordinal);
    }

    /// <summary>Who only opens connections, or sends half a request, keeps the others out for a few seconds and no longer.</summary>
    [Fact]
    public async Task The_ninth_connection_is_closed_and_a_slow_one_does_not_stay()
    {
        await using var host = await _rig.ServeAsync();
        var slow = new List<(Socket Socket, Task<string> End)>();
        try
        {
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < 9; i++)
            {
                var socket = await _rig.ConnectAsync();
                slow.Add((socket, AdminRig.SendAsync(socket, Start)));
            }

            // Which of the nine is one too many is not said. It gets no answer, and the others stay.
            Assert.Equal("", await await Task.WhenAny(slow.Select(s => s.End)));
            Assert.Equal(8, slow.Count(s => !s.End.IsCompleted));
            Assert.StartsWith("mapvolt: ", await _rig.FailsAsync("status"), StringComparison.Ordinal);
            Assert.Equal((200, "0"), await StatusAsync(host.Client));

            Assert.DoesNotContain(await Task.WhenAll(slow.Select(s => s.End)), a =>
                a.Contains(" 200 ", StringComparison.Ordinal)
            );
            // 5 s for the headers. The framework looks once a second, and its own limit would be 30 s.
            Assert.InRange(watch.Elapsed.TotalSeconds, 4, 20);
        }
        finally
        {
            slow.ForEach(s => s.Socket.Dispose());
        }
        Assert.StartsWith("No revision is active yet", await _rig.AnswerAsync("status"), StringComparison.Ordinal);
    }

    private static async Task<(int, string)> StatusAsync(HttpClient client)
    {
        var answer = await GetAsync(client, AccessHost.WmsCapabilities);
        return (answer.Status, answer.Revision);
    }

    /// <summary>
    /// A list of a long history reads for a while. Here it waits for a pipe that nobody writes to. Meanwhile the state is
    /// still answered, because it needs no file.
    /// </summary>
    [Fact]
    public async Task Only_one_command_reads_revisions_at_a_time()
    {
        _rig.Folder.ApplyMany("one", "two");
        await using var host = await _rig.ServeAsync();
        var file = _rig.Folder.File("revisions/000001.yaml");
        File.Delete(file);
        Assert.Equal(0, (await _rig.RunAsync("mkfifo", [file])).Code);
        using var http = _rig.Http();
        var list = http.GetAsync("/v1/revisions", Ct);
        try
        {
            // Either of the two may come first. As soon as the list is in, the other one is refused.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(TimeSpan.FromSeconds(40));
            var (status, text) = (200, "");
            while (status == 200)
            {
                using var second = await http.GetAsync("/v1/revisions/2", limit.Token);
                (status, text) = ((int)second.StatusCode, await second.Content.ReadAsStringAsync(Ct));
            }

            Assert.False(list.IsCompleted);
            Assert.Equal(503, status);
            Assert.Contains("another command is running", text, StringComparison.Ordinal);
            Assert.StartsWith("Revision 2 is active", await _rig.AnswerAsync("status"), StringComparison.Ordinal);
        }
        finally
        {
            // Opened for both, a pipe waits for nobody. The list finds it open and then empty.
            await using var end = new FileStream(file, FileMode.Open, FileAccess.ReadWrite);
        }
        (await list).Dispose();
        Assert.Contains("title: two", await _rig.AnswerAsync("show", "2"), StringComparison.Ordinal);
    }
}
