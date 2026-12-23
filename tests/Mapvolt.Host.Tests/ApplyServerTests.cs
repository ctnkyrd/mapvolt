using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mapvolt.Config;
using Microsoft.Extensions.DependencyInjection;
using static Mapvolt.Host.Tests.ApplyRig;

namespace Mapvolt.Host.Tests;

/// <summary>
/// <c>apply</c> and <c>rollback</c> over the socket of the server, as the command sends them, beside clients that ask for
/// maps all the time, and while the server stops.
/// </summary>
public sealed class ApplyServerTests : IClassFixture<SwitchDatabase>, IAsyncLifetime
{
    private readonly ApplyRig _rig = new(ownDesk: false);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _rig.DisposeAsync();

    private static async Task<JsonElement> SendAsync(HttpClient socket, string path, string? body, int status = 200)
    {
        using var content = body is null ? null : new StringContent(body);
        using var answer = await socket.PostAsync(path, content, Ct);
        var text = await answer.Content.ReadAsStringAsync(Ct);
        Assert.True((int)answer.StatusCode == status, $"{path}: {(int)answer.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static string Outcome(JsonElement answer) => answer.GetProperty("outcome").GetString()!;

    [Fact]
    public async Task Both_commands_work_over_the_socket_and_the_status_shows_the_new_revision()
    {
        await _rig.StartAsync();
        using var socket = _rig.Socket();
        var red = _rig.Red();

        Assert.Equal("active", Outcome(await SendAsync(socket, "/v1/apply", red)));
        var first = await _rig.MapsAsync();
        Assert.Equal("no_base", Outcome(await SendAsync(socket, "/v1/apply", Recoloured(red))));
        var second = await SendAsync(socket, "/v1/apply?base=1", Recoloured(red));
        Assert.Equal(("active", 2), (Outcome(second), second.GetProperty("revision").GetInt64()));
        Assert.Equal(1, second.GetProperty("replaced").GetInt64());
        Assert.NotEqual(first, await _rig.MapsAsync());

        var back = await SendAsync(socket, "/v1/rollback?to=1", null);

        Assert.Equal(("active", 3), (Outcome(back), back.GetProperty("revision").GetInt64()));
        Assert.Equal(1, back.GetProperty("content_of").GetInt64());
        Assert.Equal(first, await _rig.MapsAsync());
        using var status = JsonDocument.Parse(await socket.GetStringAsync("/v1/status", Ct));
        Assert.Equal(3, status.RootElement.GetProperty("revision").GetInt64());
        Assert.Equal(1, status.RootElement.GetProperty("content_of").GetInt64());
        Assert.Equal(["Revision 1 is active.", "Revision 2 is active.", "Revision 3 is active."], _rig.Told());
        Assert.Equal(3, await _rig.StartAgainAsync());
    }

    /// <summary>Until a command has looked, the server does not know. Afterwards the status says it to everybody.</summary>
    [Theory]
    [InlineData("1\n", """{"served":1,"active":2}""")]
    [InlineData("x", """{"served":null,"active":2}""")] // the server serves nothing
    public async Task The_status_says_that_a_restart_is_needed(string atTheStart, string expected)
    {
        _rig.Stored(_rig.Red(), Recoloured(_rig.Red()));
        _rig.Folder.Write("active", atTheStart);
        await _rig.StartAsync();
        using var socket = _rig.Socket();
        Assert.Equal("null", await NeededAsync());

        _rig.Folder.Write("active", "2\n");
        Assert.Equal("needs_restart", Outcome(await SendAsync(socket, "/v1/rollback?to=1", null)));

        Assert.Equal(expected, await NeededAsync());
        Assert.Equal(2, await _rig.StartAgainAsync());
        Assert.Equal("null", await NeededAsync());

        async Task<string> NeededAsync()
        {
            using var status = JsonDocument.Parse(await socket.GetStringAsync("/v1/status", Ct));
            return status.RootElement.GetProperty("needs_restart").GetRawText();
        }
    }

    [Theory]
    [InlineData("apply", "base")]
    [InlineData("rollback", "to")]
    public async Task A_number_that_is_wrong_or_given_twice_is_refused_and_nothing_changes(string command, string name)
    {
        _rig.Stored(_rig.Red(), _rig.Red());
        await _rig.StartAsync();
        using var socket = _rig.Socket();
        var body = command == "apply" ? _rig.Blue() : null;
        var files = _rig.Files();

        foreach (var wrong in new[] { "", "0", "-1", "+2", "%202", "2.0", "x", "9223372036854775808", $"2&{name}=2" })
        {
            await SendAsync(socket, $"/v1/{command}?{name}={wrong}", body, 400);
        }
        if (command == "rollback")
        {
            await SendAsync(socket, "/v1/rollback", null, 400);
            await SendAsync(socket, "/v1/rollback?to=1", "a body", 413);
        }
        else
        {
            // Only the head: the server refuses by the length, and closes before all of the document is sent.
            using var raw = await _rig.ConnectAsync();
            var head = $"POST /v1/apply?base=2 HTTP/1.1\r\nHost: x\r\nContent-Length: {(4 * 1024 * 1024) + 1}\r\n\r\n";
            Assert.StartsWith("HTTP/1.1 413", await AdminRig.SendAsync(raw, head), StringComparison.Ordinal);
            using var broken = new ByteArrayContent([0x23, 0xC3, 0x28]);
            using var refused = await socket.PostAsync("/v1/apply?base=2", broken, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
        using var read = await socket.GetAsync($"/v1/{command}?{name}=1", Ct);
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode); // a page that is only read changes nothing
        Assert.Equal(files, _rig.Files());
        Assert.Equal(2, _rig.Served);
    }

    /// <summary>Nobody has tried before whether the server notices this while it only waits for a database.</summary>
    [Fact]
    public async Task A_client_that_closes_the_socket_during_the_compile_ends_the_apply()
    {
        _rig.Stored(_rig.Red());
        await _rig.StartAsync();
        var blue = _rig.Blue();
        _rig.Proxy.Freeze();
        using (var client = _rig.Socket())
        {
            var work = SendAsync(client, "/v1/apply?base=1", blue);
            await LoopRig.UntilAsync(() => _rig.Proxy.Accepted > 0, "a table is asked");
            client.CancelPendingRequests();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        }
        using var socket = _rig.Socket();
        var same = _rig.Red();
        await SwitchHost.UntilAsync(
            async () => Outcome(await SendAsync(socket, "/v1/apply?base=1", same)) == "same",
            "the gate is free, while the database is still silent"
        );
        _rig.Proxy.Thaw();
        Assert.Equal("active", Outcome(await SendAsync(socket, "/v1/apply?base=1", blue)));
        Assert.Equal(2, _rig.Served);
    }

    /// <summary>A colour of one layer changes and another layer goes. Who asks for the third one notices nothing.</summary>
    [Fact]
    public async Task No_request_of_a_layer_that_did_not_change_fails_and_a_rollback_gives_the_same_bytes()
    {
        const string Styles = "styles: { default: { rules: [ { fill: \"#c01010\" } ] } }";
        var before =
            _rig.Red()
            + $"\n  changing: {{ source: city_a, table: switch_tests_a.places, {Styles} }}"
            + "\n  going: { source: city_a, table: switch_tests_a.places }\n";
        var at = before.IndexOf("  changing:", StringComparison.Ordinal);
        var after = before[..at] + Recoloured(before[at..]);
        after = after[..after.IndexOf("  going:", StringComparison.Ordinal)];
        _rig.Stored(before);
        await _rig.StartAsync();
        string[] kept = [SwitchHost.Map, SwitchHost.Json, SwitchHost.Hits];
        string[] others = [Of("changing"), Of("going")];
        var first = new Dictionary<string, string>();
        foreach (var path in others.Append(SwitchHost.Map).Append(SwitchHost.Json))
        {
            first[path] = Same(await _rig.GetAsync(path));
        }

        var failed = new ConcurrentQueue<string>();
        var seen = new ConcurrentDictionary<string, int>();
        using var end = new CancellationTokenSource();
        var clients = Enumerable.Range(0, 9).Select(n => Task.Run(() => AskAsync(kept[n % 3]), Ct)).ToArray();
        try
        {
            using var socket = _rig.Socket();
            for (var number = 1; number <= 9; number += 2)
            {
                Assert.Equal("active", Outcome(await SendAsync(socket, $"/v1/apply?base={number}", after)));
                Assert.NotEqual(first[others[0]], Same(await _rig.GetAsync(others[0])));
                Assert.NotEqual(first[others[1]], Same(await _rig.GetAsync(others[1])));
                Assert.Equal("active", Outcome(await SendAsync(socket, "/v1/rollback?to=1", null)));
                foreach (var (path, body) in first)
                {
                    Assert.Equal(body, Same(await _rig.GetAsync(path)));
                }
            }
        }
        finally
        {
            await end.CancelAsync();
            await Task.WhenAll(clients).WaitAsync(Limit, CancellationToken.None);
        }
        Assert.Empty(failed);
        Assert.True(seen.Count > 5, $"The clients saw {seen.Count} of 11 revisions, so they prove little.");

        // Every byte, but not the time that a page of features carries.
        static string Same(Got got) =>
            Regex.Replace(Encoding.Latin1.GetString(got.Body), "\"timeStamp\": ?\"[^\"]*\"", "");
        static string Of(string layer) =>
            SwitchHost.Map.Replace("LAYERS=places", $"LAYERS={layer}", StringComparison.Ordinal);

        async Task AskAsync(string path)
        {
            while (!end.IsCancellationRequested)
            {
                try
                {
                    var got = await _rig.GetAsync(path);
                    seen.AddOrUpdate(got.Revision!, 1, (_, n) => n + 1);
                    if (got.Status != 200 || (first.TryGetValue(path, out var body) && body != Same(got)))
                    {
                        failed.Enqueue($"{path}: {got.Status}, revision {got.Revision}");
                    }
                }
                catch (Exception error)
                {
                    failed.Enqueue($"{path}: {error.Message}");
                }
            }
        }
    }

    [Fact]
    public async Task A_stop_during_the_compile_is_told_to_the_client_and_leaves_the_directory_free()
    {
        _rig.Stored(_rig.Red());
        await _rig.StartAsync();
        var blue = _rig.Blue();
        _rig.Proxy.Freeze();
        using var socket = _rig.Socket();
        var work = SendAsync(socket, "/v1/apply?base=1", blue);
        await LoopRig.UntilAsync(() => _rig.Proxy.Accepted > 0, "a table is asked");

        await _rig.App.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(6), Ct);

        Assert.Equal("stopping", Outcome(await work.WaitAsync(Limit, Ct)));
        Assert.Equal(0, _rig.App.Services.GetRequiredService<Outcome>().ExitCode);
        Assert.Equal(1, await _rig.StartAgainAsync());
        Assert.Equal(2, _rig.Files().Length);
    }

    /// <summary>
    /// At moments spread over the length of a whole apply, which is measured first. Whatever the client reads is what the
    /// next start serves, and that start finds the lock free. A request that the server has not read when it stops may end
    /// without an answer. Then nothing is stored.
    /// </summary>
    [Fact]
    public async Task A_stop_at_any_moment_of_an_apply_leaves_what_the_client_was_told()
    {
        const int Stops = 16;
        var texts = new[] { _rig.Red(), Recoloured(_rig.Red()) };
        _rig.Stored(texts[0]);
        await _rig.StartAsync();
        var clock = Stopwatch.StartNew();
        using (var alone = _rig.Socket())
        {
            Assert.Equal("active", Outcome(await SendAsync(alone, "/v1/apply?base=1", texts[1])));
        }
        var length = clock.Elapsed;
        var told = new List<string>();
        for (var n = 1; n <= Stops; n++)
        {
            var served = _rig.Served!.Value;
            using var socket = _rig.Socket();
            // The two documents in turn, by what is served, so that none is the active one.
            var next = _rig.Folder.Read(served).Text == texts[0] ? texts[1] : texts[0];
            var before = _rig.Files();
            var work = SendAsync(socket, $"/v1/apply?base={served}", next);
            await Task.Delay(length * n / Stops, Ct);

            await _rig.App.StopAsync(Ct).WaitAsync(Limit, Ct);

            JsonElement? answer = null;
            try
            {
                answer = await work.WaitAsync(Limit, Ct);
            }
            catch (Exception ended) when (ended is HttpRequestException or SocketException)
            {
                // On macOS the client itself can fail with a SocketException, if the server goes away while it connects.
                Assert.Equal(before, _rig.Files());
            }
            var outcome = answer is { } read ? Outcome(read) : "closed";
            Assert.True(outcome is "active" or "stopping" or "closed", $"Round {n}: {answer}");
            told.Add(outcome);
            Assert.Equal(0, _rig.App.Services.GetRequiredService<Outcome>().ExitCode);
            var expected = outcome == "active" ? answer!.Value.GetProperty("revision").GetInt64() : served;
            Assert.Equal(expected, await _rig.StartAgainAsync());
        }
        Assert.Contains(told, outcome => outcome != "closed");
        TestContext.Current.TestOutputHelper?.WriteLine(string.Join(' ', told));
    }
}
