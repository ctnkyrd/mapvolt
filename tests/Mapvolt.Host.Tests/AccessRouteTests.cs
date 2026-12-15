using System.Net.Sockets;
using Mapvolt.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.AccessHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The guard: a route is open or asks for rights, and a route without the mark is not served while clients exist. The
/// step notes and does not answer; the handler takes its own snapshot; nothing of one request reaches the next.
/// </summary>
public sealed class AccessRouteTests
{
    [Fact]
    public async Task Every_route_answers_401_without_a_key_when_nothing_is_public_or_is_on_the_open_list()
    {
        await using var host = await StartAsync();
        host.Activate(host.NothingPublic());
        var routes = Routes(host).ToArray();
        Assert.Contains(routes, r => r.Path == "/wms");
        Assert.Contains(routes, r => r.Path == "/wfs");

        foreach (var (path, method) in routes)
        {
            var answer = await host.SendAsync(new HttpMethod(method), path);
            if (OpenRoutes.Contains(path))
            {
                Assert.True(answer.Status is 200 or 503, $"{method} {path} is open, but answered {answer}");
            }
            else
            {
                Assert.True(answer.Status == 401, $"{method} {path} is neither open nor asks for rights: {answer}");
            }
        }
    }

    [Fact]
    public async Task A_route_without_the_mark_is_answered_with_500_and_an_error_line_while_clients_exist()
    {
        var reached = 0;
        await using var host = await StartAsync(app =>
        {
            app.MapGet("/unmarked", () => Interlocked.Increment(ref reached).ToString());
            app.MapGet("/marked", () => "served").WithMetadata(new AsksRights());
        });
        host.Activate(host.Restricted());

        var refused = await host.GetAsync("/unmarked");
        var marked = await host.GetAsync("/marked");

        Assert.True(refused.Status == 500, $"A route without the mark was served while clients exist: {refused}");
        Assert.Equal(0, Volatile.Read(ref reached));
        Assert.Contains((LogLevel.Error, Unmarked("GET", "/unmarked")), host.Logs.Lines);
        Assert.Equal(200, marked.Status);
        Assert.Equal("served", marked.Body);

        host.Activate(host.Open());
        Assert.Equal(200, (await host.GetAsync("/unmarked")).Status);
        Assert.Equal(1, Volatile.Read(ref reached));
    }

    [Fact]
    public async Task A_method_that_a_route_does_not_offer_gets_the_405_of_the_framework_and_no_error_line()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());

        foreach (var path in new[] { WmsCapabilities, WfsCapabilities })
        {
            foreach (var credential in new[] { null, Bearer(host.UnknownKey), Bearer(host.PlanningKey) })
            {
                var answer = await host.SendAsync(HttpMethod.Post, path, credential);
                var what = $"POST {path} with '{credential ?? "nothing"}'";

                Assert.True(answer.Status == 405, $"{what}: expected 405, got {answer}");
                Assert.NotEmpty(answer.Values("Allow"));
                Assert.Empty(AccessHeaderTests.Broken(answer, credential is not null, clients: true, what, path));
            }
        }
        Assert.DoesNotContain(host.Logs.Lines, l => l.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task The_step_notes_and_does_not_answer_a_route_whose_module_never_asks()
    {
        await using var host = await StartAsync(app =>
            app.MapGet("/marked", () => "served").WithMetadata(new AsksRights())
        );
        host.Activate(host.NothingPublic());

        foreach (var credential in new[] { Bearer(host.UnknownKey), "Digest x", Bearer(host.SurveyorsKey) })
        {
            var answer = await host.GetAsync("/marked", credential);
            Assert.True(answer.Status == 200 && answer.Body == "served", $"'{credential}': {answer}");
            Assert.Empty(AccessHeaderTests.Broken(answer, credential: true, clients: true, $"/marked, '{credential}'"));
        }
    }

    [Theory]
    [InlineData(WmsCapabilities, "Bearer")]
    [InlineData(WmsCapabilities, "Basic")]
    [InlineData(WfsCapabilities, "Bearer")]
    [InlineData("/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType&TYPENAMES=roads", "Basic")]
    public async Task A_wrong_key_never_gets_the_public_answer_when_clients_appear_between_the_step_and_the_handler(
        string target,
        string scheme
    )
    {
        await using var host = await StartAsync(tripping: true);
        var restricted = host.Restricted();
        host.Activate(host.Open());
        foreach (var key in new[] { host.UnknownKey, host.RevokedKey })
        {
            host.Activate(host.Open());
            host.Trip!.Arm(() => host.State.Activate(restricted));

            var answer = await host.GetAsync(target, scheme == "Bearer" ? Bearer(key) : Basic(key));

            Assert.True(
                host.Trip.Fired,
                "The key was not looked up while the snapshot had no clients. Every credential that starts with mvk1_ "
                    + "is looked up in the access step, whatever the snapshot says."
            );
            Assert.Equal(
                restricted.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                answer.Revision
            );
            Assert.True(answer.Status == 401, $"A wrong key got the answer of a snapshot with clients: {answer}");
            Assert.Contains(NoValidKey, answer.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_wrong_key_gets_the_answer_of_today_when_clients_go_between_the_step_and_the_handler()
    {
        await using var host = await StartAsync(tripping: true);
        var open = host.Open();
        host.Activate(open);
        var today = await host.GetAsync(WmsCapabilities);
        host.Activate(host.Restricted());
        host.Trip!.Arm(() => host.State.Activate(open));

        var answer = await host.GetAsync(WmsCapabilities, Bearer(host.UnknownKey));

        Assert.True(host.Trip.Fired, "The key was not looked up in the access step.");
        Assert.True(
            answer.Status == 200 && answer.Body == today.Body,
            $"Without clients a key means nothing: {answer}"
        );
        Assert.Empty(AccessHeaderTests.Broken(answer, credential: true, clients: false, "after the change"));
    }

    [Fact]
    public async Task The_second_of_two_requests_on_one_connection_is_anonymous()
    {
        await using var host = await StartAsync();
        var connections = 0;
        using var client = new HttpClient(
            new SocketsHttpHandler
            {
                MaxConnectionsPerServer = 1,
                ConnectCallback = async (context, ct) =>
                {
                    Interlocked.Increment(ref connections);
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    await socket.ConnectAsync(context.DnsEndPoint, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                },
            }
        )
        {
            BaseAddress = host.Client.BaseAddress,
        };

        host.Activate(host.Restricted());
        var first = await host.GetAsync(WmsCapabilities, Bearer(host.PlanningKey), client: client);
        var second = await host.GetAsync(WmsCapabilities, client: client);
        var third = await host.GetAsync(WmsCapabilities, Bearer(host.UnknownKey), client: client);
        var fourth = await host.GetAsync(WmsCapabilities, client: client);
        host.Activate(host.NothingPublic());
        var fifth = await host.GetAsync(WfsCapabilities, Basic(host.PlanningKey), client: client);
        var sixth = await host.GetAsync(WfsCapabilities, client: client);

        Assert.Equal(1, Volatile.Read(ref connections));
        Assert.True(
            first.Body.Contains("parcels", StringComparison.Ordinal),
            $"The key of planning was not known: {first}"
        );
        Assert.True(second.Status == 200 && !second.Body.Contains("parcels", StringComparison.Ordinal), $"{second}");
        Assert.Equal(401, third.Status);
        Assert.True(fourth.Status == 200 && fourth.Body == second.Body, $"After a wrong key: {fourth}");
        Assert.Equal(200, fifth.Status);
        Assert.True(sixth.Status == 401 && !sixth.Body.Contains(NoValidKey, StringComparison.Ordinal), $"{sixth}");
    }

    private static IEnumerable<(string Path, string Method)> Routes(AccessHost host)
    {
        foreach (var endpoint in host.Endpoints.OfType<RouteEndpoint>())
        {
            // A parameter of a pattern gets a plain value.
            var path =
                "/"
                + string.Join(
                    '/',
                    endpoint.RoutePattern.PathSegments.Select(s =>
                        s.IsSimple && s.Parts[0].IsLiteral
                            ? ((Microsoft.AspNetCore.Routing.Patterns.RoutePatternLiteralPart)s.Parts[0]).Content
                            : "x"
                    )
                );
            foreach (
                var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [HttpMethods.Get]
            )
            {
                yield return (path, method);
            }
        }
    }
}
