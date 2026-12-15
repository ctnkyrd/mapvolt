using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.AccessHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// Requests refused for want of a valid key give at most one line a minute, with their count, and never an address, a
/// user name or a key. A request counts when a module asked for its client and got 401 because it has no valid key. No
/// count is lost: one minute after the first request that a line does not count yet, a line counts it, also when no
/// request follows. The step reads the time from the clock of the file of keys, which the rig moves.
/// </summary>
public sealed partial class FailureLineTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The text of the line, Warning. When the file of keys gives no valid key at all, the reason of the file follows it.
    /// </summary>
    public static string Failed(int count) =>
        $"access: {count} request(s) had no valid access key since the last line about them.";

    [GeneratedRegex(@"^access: (\d+) request\(s\) had no valid access key since the last line about them\.(?: (.+))?$")]
    private static partial Regex FailureLine();

    private static (int Count, string? Reason)[] Failures(AccessHost host) =>
        [
            .. host
                .Logs.Lines.Select(l => (l.Level, Match: FailureLine().Match(l.Text)))
                .Where(l => l.Match.Success)
                .Select(l =>
                {
                    Assert.Equal(LogLevel.Warning, l.Level);
                    var reason = l.Match.Groups[2];
                    return (
                        int.Parse(l.Match.Groups[1].Value, CultureInfo.InvariantCulture),
                        reason.Success ? reason.Value : null
                    );
                }),
        ];

    private static string Shown(AccessHost host) =>
        "Lines of the log:\n" + string.Join('\n', host.Logs.Lines.Select(l => $"{l.Level}: {l.Text}"));

    /// <summary>
    /// The lines count <paramref name="expected"/> requests in all, in at most <paramref name="mostLines"/> lines. A line
    /// may be written on another thread after the clock moved, so the count is awaited, never longer than 10 s.
    /// </summary>
    private static async Task CountedAsync(AccessHost host, int expected, int mostLines)
    {
        var limit = DateTime.UtcNow.AddSeconds(10);
        while (Failures(host).Sum(l => l.Count) < expected && DateTime.UtcNow < limit)
        {
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
        var lines = Failures(host);
        Assert.True(lines.Sum(l => l.Count) == expected, $"Expected {expected} counted. {Shown(host)}");
        Assert.True(lines.Length <= mostLines, $"Expected at most {mostLines} line(s). {Shown(host)}");
    }

    private static async Task RefusedAsync(AccessHost host, string target, string? authorization)
    {
        var answer = await host.GetAsync(target, authorization);
        Assert.True(answer.Status == 401, $"{target}: expected 401, got {answer}");
    }

    [Fact]
    public async Task Two_hundred_wrong_keys_in_a_minute_give_their_count_a_minute_later_and_quiet_minutes_give_no_line()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());

        for (var i = 0; i < 200; i++)
        {
            await RefusedAsync(host, WmsCapabilities, Bearer(host.UnknownKey));
        }
        Assert.True(Failures(host).Length <= 1, Shown(host));

        host.Keys.Clock.Advance(Minute);
        await CountedAsync(host, 200, mostLines: 2);
        Assert.NotEmpty(Failures(host));

        var lines = Failures(host).Length;
        host.Keys.Clock.Advance(5 * Minute);
        Assert.Equal(lines, Failures(host).Length);
    }

    [Fact]
    public async Task There_is_at_most_one_line_a_minute()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        var wrong = Bearer(host.UnknownKey);

        await RefusedAsync(host, WmsCapabilities, wrong);
        var afterFirst = Failures(host).Length;
        host.Keys.Clock.Advance(TimeSpan.FromSeconds(30));
        await RefusedAsync(host, WfsCapabilities, wrong);
        host.Keys.Clock.Advance(TimeSpan.FromSeconds(29));
        await RefusedAsync(host, WmsCapabilities, wrong);
        Assert.True(Failures(host).Length == afterFirst, $"A second line within the first minute. {Shown(host)}");

        host.Keys.Clock.Advance(TimeSpan.FromSeconds(1));
        await CountedAsync(host, 3, mostLines: 2);
        var atOneMinute = Failures(host).Length;

        host.Keys.Clock.Advance(TimeSpan.FromSeconds(1));
        await RefusedAsync(host, WmsCapabilities, wrong);
        host.Keys.Clock.Advance(TimeSpan.FromSeconds(30));
        await RefusedAsync(host, WmsCapabilities, wrong);
        Assert.True(Failures(host).Length <= atOneMinute + 1, $"Two lines within a minute. {Shown(host)}");

        host.Keys.Clock.Advance(Minute);
        await CountedAsync(host, 5, mostLines: 3);
    }

    [Fact]
    public async Task Every_401_for_want_of_a_valid_key_counts_and_nothing_else_does()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        const string Map =
            "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=parcels&STYLES=&CRS=EPSG:3857"
            + "&BBOX=3200000,4800000,3201000,4800500&WIDTH=64&HEIGHT=64&FORMAT=image/png";

        // Counted: eight requests, each refused because it has no valid key.
        await RefusedAsync(host, WmsCapabilities, Bearer(host.UnknownKey));
        await RefusedAsync(host, WfsCapabilities, Basic(host.RevokedKey));
        await RefusedAsync(host, Map, Bearer(host.ExpiredKey));
        await RefusedAsync(host, WmsCapabilities, "Digest username=\"planning\", response=\"0a1b\"");
        await RefusedAsync(host, WfsCapabilities, "Bearer");
        await RefusedAsync(host, WmsCapabilities + "&key=" + host.UnknownKey.Key, null);
        await RefusedAsync(host, WfsCapabilities + "&KEY=" + host.PlanningKey.Key, null);
        var twice = await host.SendRawAsync(
            $"GET {WmsCapabilities} HTTP/1.1\r\nHost: localhost\r\n"
                + $"Authorization: {Bearer(host.PlanningKey)}\r\nAuthorization: {Bearer(host.PlanningKey)}\r\n"
        );
        Assert.Equal(401, twice.Status);

        // Not counted: no key at all, a valid key, a valid key of a client that is not named, and the routes that read no key.
        await RefusedAsync(host, Map, null);
        Assert.Equal(200, (await host.GetAsync(WmsCapabilities, Bearer(host.PlanningKey))).Status);
        Assert.Equal(403, (await host.GetAsync(WmsCapabilities, Bearer(host.SurveyorsKey))).Status);
        foreach (var open in OpenRoutes)
        {
            Assert.Equal(200, (await host.GetAsync(open, Bearer(host.UnknownKey))).Status);
            Assert.Equal(200, (await host.GetAsync(open + "?key=" + host.UnknownKey.Key)).Status);
        }
        Assert.Equal(404, (await host.GetAsync("/nothing", Bearer(host.UnknownKey))).Status);

        host.Keys.Clock.Advance(Minute);
        await CountedAsync(host, 8, mostLines: 2);
    }

    [Fact]
    public async Task Without_clients_a_wrong_key_is_not_refused_and_not_counted()
    {
        await using var host = await StartAsync();
        host.Activate(host.Open());

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(200, (await host.GetAsync(WmsCapabilities, Bearer(host.UnknownKey))).Status);
        }
        host.Keys.Clock.Advance(Minute);

        Assert.True(Failures(host).Length == 0, Shown(host));
    }

    [Fact]
    public async Task Requests_at_the_same_time_are_all_counted()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());

        await Task.WhenAll(
            Enumerable
                .Range(0, 100)
                .Select(i =>
                    RefusedAsync(host, i % 2 == 0 ? WmsCapabilities : WfsCapabilities, Bearer(host.UnknownKey))
                )
        );
        host.Keys.Clock.Advance(Minute);

        await CountedAsync(host, 100, mostLines: 2);
    }

    /// <summary>When no check of the file has ended for 10 s, no key is valid, and the line says why.</summary>
    [Fact]
    public async Task When_the_file_of_keys_is_stale_the_line_gives_the_reason()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        host.Keys.Clock.Advance(KeyFile.StaleAfter);
        var problem = host.Keys.File.Problem;
        Assert.NotNull(problem);

        for (var i = 0; i < 3; i++)
        {
            await RefusedAsync(host, WmsCapabilities, Bearer(host.PlanningKey));
        }
        host.Keys.Clock.Advance(Minute);

        await CountedAsync(host, 3, mostLines: 2);
        Assert.All(Failures(host), l => Assert.Equal(problem, l.Reason));
    }

    [Fact]
    public async Task The_line_names_no_address_no_user_name_and_no_key_and_no_line_names_the_user()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        const string User = "ayşe.yılmaz@belediye.example";

        await RefusedAsync(host, WmsCapabilities, Basic(host.UnknownKey, User));
        await RefusedAsync(host, WmsCapabilities, Basic(host.RevokedKey, User));
        await RefusedAsync(host, WfsCapabilities + "&key=" + host.UnknownKey.Key, null);
        host.Keys.Clock.Advance(Minute);

        await CountedAsync(host, 3, mostLines: 2);
        foreach (var (level, text) in host.Logs.Lines)
        {
            Assert.DoesNotContain("ayşe", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("yılmaz", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("mvk1_", text, StringComparison.Ordinal);
            if (FailureLine().IsMatch(text))
            {
                Assert.DoesNotContain("127.0.0.1", text, StringComparison.Ordinal);
                Assert.DoesNotContain("::1", text, StringComparison.Ordinal);
                Assert.DoesNotContain(host.UnknownKey.Id, text, StringComparison.Ordinal);
                Assert.DoesNotContain(host.RevokedKey.Id, text, StringComparison.Ordinal);
            }
        }
    }
}
