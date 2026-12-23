using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Mapvolt.Config.Tests;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The commands against a server that is broken, older or false. Whatever comes back: exit code 1, nothing on standard
/// output, and a sentence that says what to do.
/// </summary>
[Trait("Package", "Admin")]
public sealed partial class AdminClientTests : IDisposable
{
    internal const string Ended =
        "mapvolt: The connection to the server ended, or it took too long to answer. This command changes nothing. Try "
        + "again.\n";
    private const string NotReadable =
        "mapvolt: The answer of the server is too large or cannot be read. Nothing was printed. Run mapvolt status to see "
        + "what is active.\n";
    private const string Defect =
        "mapvolt: The server could not do this because of an error in Mapvolt. Its log says more. Run mapvolt status before "
        + "you do anything else.\n";

    private readonly AdminRig _rig = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _rig.Dispose();

    /// <summary>Listens in the place of the server and answers every request with the same bytes.</summary>
    private sealed class FalseServer : IAsyncDisposable
    {
        private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        private readonly CancellationTokenSource _end = new();
        private readonly Task _running;
        private readonly string _place;

        /// <param name="answer">Writes the answer. The connection is closed when it returns.</param>
        public FalseServer(AdminRig rig, Func<Stream, CancellationToken, Task> answer)
        {
            _place = rig.Admin;
            Directory.CreateDirectory(_place);
            _listener.Bind(new UnixDomainSocketEndPoint(rig.Socket));
            _listener.Listen();
            _running = RunAsync(answer);
        }

        public FalseServer(AdminRig rig, string answer)
            : this(rig, (stream, ct) => stream.WriteAsync(Encoding.UTF8.GetBytes(answer), ct).AsTask()) { }

        public int Requests { get; private set; }

        private async Task RunAsync(Func<Stream, CancellationToken, Task> answer)
        {
            var buffer = new byte[4096];
            while (!_end.IsCancellationRequested)
            {
                try
                {
                    using var socket = await _listener.AcceptAsync(_end.Token);
                    await using var stream = new NetworkStream(socket);
                    if (await stream.ReadAsync(buffer, _end.Token) == 0)
                    {
                        continue; // it only looked whether somebody is there
                    }
                    Requests++;
                    await answer(stream, _end.Token);
                }
                catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
                {
                    // The client left, or the test is over.
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _end.CancelAsync();
            await _running;
            _listener.Dispose();
            _end.Dispose();
            Directory.Delete(_place, recursive: true);
        }
    }

    private static string Http(string body, string status = "200 OK", int? length = null, string more = "") =>
        $"HTTP/1.1 {status}\r\nMapvolt-Version: {MapvoltHost.Version}\r\n{more}Content-Type: application/json\r\n"
        + $"Content-Length: {length ?? Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";

    private async Task FailsAsync(string error, string answer)
    {
        await using var server = new FalseServer(_rig, answer);
        foreach (var command in new[] { "status", "history", "show" })
        {
            Assert.Equal((command, error), (command, await _rig.FailsAsync(command)));
        }
        Assert.Equal(3, server.Requests); // nothing is asked twice, and no redirect is followed
    }

    [Fact]
    public Task An_answer_that_ends_too_early() => FailsAsync(Ended, Http("""{"a":""", length: 100));

    [Fact]
    public Task A_connection_without_an_answer() => FailsAsync(Ended, "");

    /// <summary>A server does this to somebody that it does not know, and when all its places are taken.</summary>
    [Fact]
    public async Task A_connection_that_is_closed_at_once()
    {
        Directory.CreateDirectory(_rig.Admin);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(_rig.Socket));
        listener.Listen();
        for (var i = 0; i < 10; i++)
        {
            var command = _rig.FailsAsync("status");
            while (!command.IsCompleted)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                var next = listener.AcceptAsync(stop.Token).AsTask();
                if (await Task.WhenAny(next, command) == next)
                {
                    (await next).Dispose();
                }
                await stop.CancelAsync();
            }
            Assert.Equal(Ended, await command);
        }
    }

    /// <summary>The sentence is the one of the command: what the server sends is for programs.</summary>
    [Fact]
    public Task A_server_that_is_busy_with_another_command() =>
        FailsAsync(
            "mapvolt: Another command is running on this server. Try again in a moment. Nothing was changed.\n",
            Http("""{"error":"another command is running"}""", "503 Service Unavailable")
        );

    [Theory]
    [InlineData("302 Found")]
    [InlineData("500 Internal Server Error")]
    public Task An_answer_that_is_an_error(string status) =>
        FailsAsync(Defect, Http("""{"error":"x"}""", status, more: "Location: http://127.0.0.1:1/\r\n"));

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("deep")]
    public async Task An_answer_of_another_form(string body)
    {
        var deep = new string('[', 100_000) + new string(']', 100_000);
        await using var server = new FalseServer(_rig, Http(body == "deep" ? deep : body));

        Assert.Equal(NotReadable, await _rig.FailsAsync("status"));
        Assert.Equal(NotReadable, await _rig.FailsAsync("history"));
    }

    /// <summary>16 MiB, and 64 MiB for a history. The client gives up at the limit and not when its memory is full.</summary>
    [Theory]
    [InlineData("status", 16)]
    [InlineData("show", 16)]
    [InlineData("history", 64)]
    public async Task An_answer_without_an_end(string command, int limit)
    {
        long sent = 0;
        await using var server = new FalseServer(_rig, async (stream, ct) =>
        {
            var part = Encoding.ASCII.GetBytes("10000\r\n" + new string(' ', 0x10000) + "\r\n");
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n"u8.ToArray(), ct);
            while (true)
            {
                await stream.WriteAsync(part, ct);
                sent += 0x10000;
            }
        });

        Assert.Equal(NotReadable, await _rig.FailsAsync(command));
        // What waits in the buffers of the two processes comes on top.
        Assert.InRange(Interlocked.Read(ref sent) / 1024 / 1024, limit, limit + 4);
    }

    [Fact]
    public async Task A_server_that_says_nothing_is_left_after_10_seconds()
    {
        await using var server = new FalseServer(_rig, (_, ct) => Task.Delay(Timeout.Infinite, ct));
        var watch = Stopwatch.StartNew();

        Assert.Equal(Ended, await _rig.FailsAsync("status"));

        Assert.InRange(watch.Elapsed.TotalSeconds, 9, 30); // the start of the program comes on top
    }

    [Fact]
    public async Task An_older_server_is_named_with_both_versions()
    {
        var old = Http("""{"error":"x"}""", "404 Not Found").Replace(MapvoltHost.Version, "0.0.1");
        await using var server = new FalseServer(_rig, old);

        Assert.Equal(
            $"mapvolt: The running server is version 0.0.1 and this command is version {MapvoltHost.Version}. Restart the "
                + $"server with version {MapvoltHost.Version}. Run mapvolt status to see what is active.\n",
            await _rig.FailsAsync("status")
        );
    }

    /// <summary>The normal case after an upgrade while the old server still runs: it lacks a field that is needed.</summary>
    [Theory]
    [InlineData("status", """{"state":"ready","revision":1}""")]
    [InlineData("history", """{"revisions":[{}]}""")]
    public async Task An_answer_of_another_version_that_cannot_be_read_names_both_versions(string command, string body)
    {
        await using var server = new FalseServer(_rig, Http(body).Replace(MapvoltHost.Version, "0.0.1"));

        Assert.Equal(
            $"mapvolt: The running server is version 0.0.1 and this command is version {MapvoltHost.Version}. Restart the "
                + $"server with version {MapvoltHost.Version}. Run mapvolt status to see what is active.\n",
            await _rig.FailsAsync(command)
        );
    }

    /// <summary>A proxy is for the network. Its variables must not lead a command away from the socket.</summary>
    [Fact]
    public async Task The_variables_of_a_proxy_change_nothing()
    {
        await using var host = await _rig.ServeAsync();
        string[] names = ["HTTP_PROXY", "http_proxy", "HTTPS_PROXY", "ALL_PROXY", "all_proxy"];

        var ran = await _rig.RunAsync(names.ToDictionary(n => n, _ => "http://127.0.0.1:1"), "status");

        Assert.Equal((0, ""), (ran.Code, ran.Error));
    }

    /// <summary>
    /// Real answers with one change: a field that this version does not know, a name that a terminal would obey, and 400
    /// random ones. The command prints them safely or refuses them, and never ends in another way.
    /// </summary>
    [Fact]
    public async Task A_changed_answer_is_printed_safely_or_refused()
    {
        _rig.Folder.ApplyMany("one", "two");
        _rig.Folder.WriteRevision(
            3,
            2,
            """
            version: 1
            sources: { city: { type: postgis, connection: "env:ADMIN_TESTS_NOT_SET" } }
            layers: { marked: { source: city, table: t.a } }
            """
        );
        _rig.Folder.Write("active", "3\n");
        var answers = new Dictionary<string, string>();
        await using (var host = await _rig.ServeAsync())
        {
            using var http = _rig.Http();
            answers["status"] = await http.GetStringAsync("/v1/status", Ct);
            answers["history"] = await http.GetStringAsync("/v1/revisions", Ct);
            var plain = await _rig.AnswerAsync("status");
            await host.StopAsync();

            Assert.Equal((0, plain, ""), await OfAsync("status", "{\"new\":[{\"a\":1}]," + answers["status"][1..]));
        }
        var (code, text, _) = await OfAsync("status", answers["status"].Replace("marked", @"\u001b[2J\u202e\nmarked"));
        Assert.Equal(0, code);
        Assert.Contains(@"\u001B[2J\u202E\u000Amarked", text, StringComparison.Ordinal);

        var random = new Random(4801);
        for (var i = 0; i < 400; i++)
        {
            var command = i % 2 == 0 ? "status" : "history";
            var changed = new StringBuilder(answers[command]);
            var at = random.Next(changed.Length);
            _ = random.Next(4) switch
            {
                0 => changed.Remove(at, Math.Min(random.Next(1, 20), changed.Length - at)),
                1 => changed.Insert(at, Pick("null", "-1", "{", "]", "\\u001b", "1e999", "\"", "\u001b", ",")),
                2 => changed.Replace(
                    Pick("true", "false", "null", "1", "3"),
                    Pick("[]", "99999999999999999999", "\"\"")
                ),
                _ => changed.Remove(at, changed.Length - at),
            };
            var (exit, output, error) = await OfAsync(command, changed.ToString());
            Assert.True(
                exit is 0 || (exit is 1 && output == "" && error.StartsWith("mapvolt: ")),
                $"{i}: {exit} {error}"
            );
            Assert.False(Control().IsMatch(output + error), $"{i}: {output}{error}");
        }

        string Pick(params string[] all) => all[random.Next(all.Length)];
    }

    /// <summary>In this process, because there are many.</summary>
    private async Task<(int Code, string Output, string Error)> OfAsync(string command, string json)
    {
        await using var server = new FalseServer(_rig, Http(json));
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await Cli.RunAsync([command, "--data-dir", _rig.Data], output, error);
        return (code, output.ToString(), error.ToString());
    }

    [GeneratedRegex(@"[\p{Cc}\p{Cf}-[\n]]")]
    private static partial Regex Control();
}
