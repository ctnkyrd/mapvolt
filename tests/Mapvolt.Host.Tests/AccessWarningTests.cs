using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.AccessHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The warning about a key in the address: at most one line a minute for each key id, with a count. The step reads the
/// time from the clock of the file of keys, which the rig moves.
/// </summary>
public sealed class AccessWarningTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task Two_hundred_requests_in_a_minute_give_one_line_and_the_next_after_it_counts_them_all()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        var target = WmsCapabilities + "&key=" + host.RevokedKey.Key;
        var first = Exposed(host.RevokedKey, Planning);

        for (var i = 0; i < 199; i++)
        {
            Assert.Equal(401, (await host.GetAsync(target)).Status);
        }
        host.Keys.Clock.Advance(Minute - TimeSpan.FromTicks(1));
        Assert.Equal(401, (await host.GetAsync(target)).Status);
        Assert.Equal([(LogLevel.Warning, first)], Lines(host));

        host.Keys.Clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal([(LogLevel.Warning, first)], Lines(host));

        Assert.Equal(401, (await host.GetAsync(target)).Status);
        Assert.Equal(
            [(LogLevel.Warning, first), (LogLevel.Warning, Exposed(host.RevokedKey, Planning, 200))],
            Lines(host)
        );
    }

    [Theory]
    [InlineData("key={unknown}&key={revoked}", "")]
    [InlineData("key=&KEY={revoked}", "")]
    [InlineData("key&key={revoked}", "")]
    [InlineData("key={revoked}&key={valid}", "revoked")]
    [InlineData("keys={revoked}&kEy={valid}&key={revoked}", "valid")]
    public async Task Only_the_first_key_parameter_is_looked_up(string parameters, string named)
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        parameters = parameters
            .Replace("{unknown}", host.UnknownKey.Key, StringComparison.Ordinal)
            .Replace("{revoked}", host.RevokedKey.Key, StringComparison.Ordinal)
            .Replace("{valid}", host.PlanningKey.Key, StringComparison.Ordinal);

        var answer = await host.GetAsync(WmsCapabilities + "&" + parameters);

        Assert.Equal(401, answer.Status);
        (LogLevel, string)[] expected = named switch
        {
            "revoked" => [(LogLevel.Warning, Exposed(host.RevokedKey, Planning))],
            "valid" => [(LogLevel.Warning, Exposed(host.PlanningKey, Planning))],
            _ => [],
        };
        Assert.Equal(expected, Lines(host));
    }

    [Fact]
    public async Task Each_key_id_has_its_own_minute_and_a_new_file_of_keys_starts_them_again()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        var revoked = WmsCapabilities + "&key=" + host.RevokedKey.Key;

        await host.GetAsync(revoked);
        await host.GetAsync(revoked);
        await host.GetAsync(WfsCapabilities + "&key=" + host.PlanningKey.Key);
        host.Keys.Applies(
            KeyRig.Content(host.PlanningKey.Line(), host.RevokedKey.Line(more: ",\"revoked\":\"2026-12-15\""))
        );
        await host.GetAsync(revoked);

        Assert.Equal(
            [
                (LogLevel.Warning, Exposed(host.RevokedKey, Planning)),
                (LogLevel.Warning, Exposed(host.PlanningKey, Planning)),
                (LogLevel.Warning, Exposed(host.RevokedKey, Planning)),
            ],
            Lines(host)
        );
    }

    private static (LogLevel, string)[] Lines(AccessHost host) =>
        [.. host.Logs.Lines.Where(l => l.Text.Contains("was sent in the address", StringComparison.Ordinal))];
}
