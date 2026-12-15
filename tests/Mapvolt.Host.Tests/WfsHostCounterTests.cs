using System.Xml.Linq;
using static Mapvolt.Host.Tests.WfsHost;

namespace Mapvolt.Host.Tests;

/// <summary>Pages refused as busy are counted by cause in their own line, beside the line of maps.</summary>
[Collection(WfsHostDatabase.Collection)]
public sealed class WfsHostCounterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The share of pages is 20% of the native budget (section 8). A managed heap of 128 MB makes the program believe in
    /// a small container, so a few pages that wait for a locked table hold all of it, and the others wait 2 s and are
    /// refused. Proposed line, beside the one of maps: "N pages refused as busy: memory at the start N, ...".
    /// </summary>
    [Fact]
    public async Task A_page_refused_for_memory_is_counted_by_its_cause_in_the_line_of_refusals()
    {
        var small = new Dictionary<string, string> { ["DOTNET_GCHeapHardLimit"] = "0x8000000" };
        await using var host = await StartAsync("limits: { deadline: 5s }", environment: small);
        (int Status, string Body)[] answers;
        await using (await WfsHostDatabase.LockAsync("many"))
        {
            answers = await Task.WhenAll(
                Enumerable
                    .Range(0, 12)
                    .Select(async _ =>
                    {
                        var (status, body, answer) = await GetAsync(host, Page("many", "&COUNT=10"));
                        answer.Dispose();
                        return (status, body);
                    })
            );
        }

        Assert.All(answers, a => Assert.True(a.Status == 503, $"{a.Status}\n{a.Body}"));
        var busy = answers.Count(a => Error(XElement.Parse(a.Body)).Text == "The server is busy.");
        Assert.True(busy > 0, "No page was refused: the share of pages is larger than this test assumes.");
        var output = await host.StopAsync();
        Assert.Matches($@"\b\d+ pages refused as busy: (.*, )?memory at the start {busy}\b", output);
        Assert.DoesNotContain("maps refused", output, StringComparison.Ordinal);
    }
}
