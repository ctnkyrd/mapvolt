using System.Net.Sockets;
using System.Text;
using Mapvolt.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.AccessHost;

namespace Mapvolt.Host.Tests;

/// <summary>Cases found by trying to break the access step: other modules, connections, races and logs.</summary>
public sealed class AccessBreakTests
{
    private const string GuardTail =
        " is neither open nor marked AsksRights, so it is answered with 500 while clients exist.";

    [Theory]
    [InlineData("Vary", "Proxy-Authorization")]
    [InlineData("Cache-Control", "public, max-age=3600, x-no-store")]
    public async Task A_header_of_the_handler_that_only_holds_a_name_as_part_of_a_token_does_not_count(
        string name,
        string value
    )
    {
        await using var host = await StartAsync(app =>
            app.MapGet(
                    "/late",
                    (RequestDelegate)(
                        context =>
                        {
                            context.Response.Headers[name] = value;
                            return context.Response.WriteAsync("late");
                        }
                    )
                )
                .WithMetadata(new AsksRights())
        );
        host.Activate(host.Restricted());

        var answer = await host.GetAsync("/late", Bearer(host.PlanningKey));

        Assert.Empty(AccessHeaderTests.Broken(answer, credential: true, clients: true, $"{name}: {value}", "/late"));
    }

    [Fact]
    public async Task While_clients_exist_a_request_without_endpoint_gets_the_empty_404_and_goes_no_further()
    {
        var reached = 0;
        await using var host = await StartAsync(app =>
        {
            app.Map("/branch", b => b.Run(c => Reach(c, ref reached)));
            app.Use((context, next) => context.Request.Path == "/later" ? Reach(context, ref reached) : next(context));
        });
        host.Activate(host.Restricted());

        foreach (var credential in new[] { null, Bearer(host.PlanningKey) })
        {
            var today = Shown(await host.GetAsync("/nowhere", credential));
            Assert.Equal(404, today.Item1);
            Assert.Equal(today, Shown(await host.GetAsync("/branch", credential)));
            Assert.Equal(today, Shown(await host.GetAsync("/later", credential)));
        }
        Assert.Equal(0, Volatile.Read(ref reached));

        host.Activate(host.Open());
        Assert.Equal(200, (await host.GetAsync("/branch")).Status);
        Assert.Equal(200, (await host.GetAsync("/later", Bearer(host.PlanningKey))).Status);
        Assert.Equal(2, Volatile.Read(ref reached));
    }

    [Fact]
    public async Task Kestrels_500_after_an_exception_keeps_nothing_of_the_handler_and_has_no_body()
    {
        await using var host = await StartAsync(app =>
            app.MapGet(
                    "/throws",
                    (RequestDelegate)(
                        context =>
                        {
                            context.Response.Headers.CacheControl = "public, max-age=3600";
                            context.Response.Headers.Expires = "Thu, 01 Jan 2099 00:00:00 GMT";
                            throw new InvalidOperationException("boom");
                        }
                    )
                )
                .WithMetadata(new AsksRights())
        );
        host.Activate(host.Restricted());

        var answer = await host.GetAsync("/throws", Bearer(host.PlanningKey));

        Assert.Equal((500, ""), (answer.Status, answer.Body));
        Assert.Empty(answer.Values("Cache-Control"));
        Assert.Empty(answer.Values("Expires"));
    }

    [Fact]
    public async Task The_guard_names_the_methods_of_the_endpoint_once_per_endpoint()
    {
        var reached = 0;
        await using var host = await StartAsync(app =>
            app.MapMethods(
                "/three",
                [HttpMethods.Get, HttpMethods.Head, HttpMethods.Options],
                (RequestDelegate)(c => Reach(c, ref reached))
            )
        );
        host.Activate(host.Restricted());

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head, HttpMethod.Options, HttpMethod.Get })
        {
            Assert.Equal(500, (await host.SendAsync(method, "/three")).Status);
        }

        Assert.Equal(0, Volatile.Read(ref reached));
        var line = Assert.Single(GuardLines(host));
        Assert.EndsWith(" /three" + GuardTail, line, StringComparison.Ordinal);
        Assert.All(["GET", "HEAD", "OPTIONS"], m => Assert.Contains(m, line, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_guard_line_never_holds_the_method_that_the_client_sent()
    {
        var reached = 0;
        await using var host = await StartAsync(app => app.Map("/any", (RequestDelegate)(c => Reach(c, ref reached))));
        host.Activate(host.Restricted());
        var sent = new[] { host.PlanningKey.Key.ToUpperInvariant(), "SECRETPART" };

        foreach (var method in sent)
        {
            Assert.Equal(500, (await host.SendRawAsync($"{method} /any HTTP/1.1\r\nHost: maps\r\n")).Status);
        }

        var line = Assert.Single(GuardLines(host));
        Assert.EndsWith(" /any" + GuardTail, line, StringComparison.Ordinal);
        Assert.All(sent, m => Assert.DoesNotContain(m, line, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_percent_encoded_key_in_the_address_gets_401_and_no_line()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());

        // Raw: System.Uri would turn %6D back into m before it is sent.
        var answer = await host.SendRawAsync(
            $"GET {WmsCapabilities}&key=%6D{host.PlanningKey.Key[1..]} HTTP/1.1\r\nHost: maps\r\n"
        );

        Assert.Equal(401, answer.Status);
        Assert.DoesNotContain(host.Logs.Lines, l => l.Text.Contains("in the address", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("unknown")]
    public async Task An_answer_from_a_snapshot_with_clients_that_came_after_the_step_varies_on_Authorization(
        string which
    )
    {
        await using var host = await StartAsync(tripping: true);
        var restricted = host.Restricted();
        host.Activate(host.Open());
        host.Trip!.Arm(() => host.State.Activate(restricted));

        var answer = await host.GetAsync(
            WmsCapabilities,
            Bearer(which == "valid" ? host.PlanningKey : host.UnknownKey)
        );

        Assert.True(host.Trip.Fired);
        Assert.Equal("12", answer.Revision);
        Assert.Empty(AccessHeaderTests.Broken(answer, credential: true, clients: true, "clients after the step"));
    }

    [Fact]
    public async Task Two_pipelined_requests_in_one_write_keep_their_own_client()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        var keyed =
            $"GET {WmsCapabilities} HTTP/1.1\r\nHost: maps\r\nAuthorization: {Bearer(host.PlanningKey)}\r\n\r\n";
        var plain = $"GET {WmsCapabilities} HTTP/1.1\r\nHost: maps\r\nConnection: close\r\n\r\n";
        var ct = TestContext.Current.CancellationToken;
        using var socket = new TcpClient();
        await socket.ConnectAsync("127.0.0.1", host.Port, ct);
        await socket.GetStream().WriteAsync(Encoding.ASCII.GetBytes(keyed + plain), ct);
        using var all = new MemoryStream();
        await socket.GetStream().CopyToAsync(all, ct);
        var text = Encoding.UTF8.GetString(all.ToArray());
        var second = text.IndexOf("HTTP/1.1 ", 10, StringComparison.Ordinal);

        Assert.True(second > 0, text);
        Assert.Contains("parcels", text[..second], StringComparison.Ordinal);
        Assert.DoesNotContain("parcels", text[second..], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Many_requests_at_once_each_get_the_answer_of_their_own_key()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        string?[] credentials = [Bearer(host.PlanningKey), null, Bearer(host.UnknownKey), Bearer(host.SurveyorsKey)];
        (int, bool)[] expected = [(200, true), (200, false), (401, false), (403, false)];

        var answers = await Bounded(800, i => host.GetAsync(WmsCapabilities, credentials[i % 4]));

        for (var i = 0; i < answers.Length; i++)
        {
            Assert.Equal(
                expected[i % 4],
                (answers[i].Status, answers[i].Body.Contains("parcels", StringComparison.Ordinal))
            );
        }
    }

    [Fact]
    public async Task A_wrong_key_never_gets_the_view_of_clients_while_snapshots_change_under_load()
    {
        await using var host = await StartAsync();
        var (open, restricted) = (host.Open(), host.Restricted());
        using var stop = new CancellationTokenSource();
        var flips = Task.Run(
            () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    host.State.Activate(open);
                    host.State.Activate(restricted);
                }
            },
            TestContext.Current.CancellationToken
        );

        var answers = await Bounded(600, _ => host.GetAsync(WmsCapabilities, Bearer(host.UnknownKey)));
        await stop.CancelAsync();
        await flips;

        Assert.All(answers.Where(a => a.Revision == "12"), a => Assert.Equal(401, a.Status));
        Assert.All(answers, a => Assert.Contains("no-store", a.Tokens("Cache-Control")));
    }

    private static Task Reach(HttpContext context, ref int reached)
    {
        Interlocked.Increment(ref reached);
        return context.Response.WriteAsync("reached");
    }

    private static (int, string, string) Shown(Answer answer) =>
        (
            answer.Status,
            answer.Body,
            string.Join(
                "; ",
                answer.Headers.Where(h => h.Key != "Date").SelectMany(h => h.Select(v => $"{h.Key}: {v}")).Order()
            )
        );

    private static string[] GuardLines(AccessHost host) =>
        [
            .. host
                .Logs.Lines.Where(l =>
                    l.Level == LogLevel.Error && l.Text.EndsWith(GuardTail, StringComparison.Ordinal)
                )
                .Select(l => l.Text),
        ];

    private static async Task<Answer[]> Bounded(int count, Func<int, Task<Answer>> send)
    {
        using var gate = new SemaphoreSlim(16);
        return await Task.WhenAll(
            Enumerable
                .Range(0, count)
                .Select(async i =>
                {
                    await gate.WaitAsync(TestContext.Current.CancellationToken);
                    try
                    {
                        return await send(i);
                    }
                    finally
                    {
                        gate.Release();
                    }
                })
        );
    }
}
