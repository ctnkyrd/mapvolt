using System.Collections.Immutable;
using System.Diagnostics;
using Mapvolt.Core;
using static Mapvolt.Config.Tests.LossWorld;

namespace Mapvolt.Config.Tests;

/// <summary>The lines about losses: their order, their limit and hidden signs. Their words are not tested here.</summary>
public sealed class ClientLossTextTests
{
    private static string[] Lines(ImmutableArray<ClientLoss> losses, int? most = null) =>
        (most is { } n ? ClientLosses.Describe(losses, n) : ClientLosses.Describe(losses)).Split(
            '\n',
            StringSplitOptions.RemoveEmptyEntries
        );

    [Theory]
    [InlineData(1, 100, 0)]
    [InlineData(100, 100, 0)]
    [InlineData(101, 100, 1)]
    [InlineData(1112, 100, 1012)]
    [InlineData(12, 5, 7)]
    public void The_first_losses_have_a_line_each_and_the_last_line_counts_the_others(int losses, int most, int others)
    {
        var numbers = Enumerable.Range(0, losses);
        ImmutableArray<ClientLoss> all = [.. numbers.Select(i => new ClientLoss(LossKind.Column, "a", $"col_{i:d4}"))];
        var lines = Lines(all, most == 100 ? null : most); // 100 is what holds if nobody says a number
        string[] named = [.. lines.Where(l => l.Contains("col_", StringComparison.Ordinal))];

        Assert.Equal(Math.Min(losses, most), named.Length);
        Assert.All(named, (line, i) => Assert.Contains($"col_{i:d4}", line, StringComparison.Ordinal));
        Assert.Equal(others > 0, lines[^1] != named[^1]);
        Assert.Contains(others > 0 ? $"{others % 1000}" : "col_", lines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void Every_kind_has_a_line_that_names_what_is_lost()
    {
        ClientLoss Right(LayerRights right, string? client) =>
            new(LossKind.Right, "roads", Right: right, Client: client);
        (ClientLoss Loss, string[] Names)[] all =
        [
            (new(LossKind.Crs, null, "EPSG:5254"), ["EPSG:5254"]),
            (new(LossKind.Client, null, "portal"), ["portal"]),
            (new(LossKind.Layer, "stops"), ["stops"]),
            (new(LossKind.Service, "roads", Right: LayerRights.Map), ["roads"]),
            (new(LossKind.Service, "roads", Right: LayerRights.Features), ["roads"]),
            (Right(LayerRights.Map, null), ["roads"]),
            (Right(LayerRights.Features, null), ["roads"]),
            (Right(LayerRights.Features, "city"), ["roads", "city"]),
            (new(LossKind.Style, "roads", "outline"), ["roads", "outline"]),
            (new(LossKind.Column, "roads", "owner"), ["roads", "owner"]),
        ];
        var lines = Lines([.. all.Select(a => a.Loss)])[^all.Length..];

        Assert.Equal(lines.Length, lines.Distinct().Count());
        Assert.All(all, (a, i) =>
            Assert.All(a.Names, name => Assert.Contains(name, lines[i], StringComparison.Ordinal))
        );
        Assert.NotEmpty(Lines([])); // nothing lost is said too
    }

    /// <summary>The names of columns come from the database.</summary>
    [Fact]
    public async Task A_hidden_sign_in_a_name_is_shown_by_its_number()
    {
        const string Name = "a\u001b[31m\n\u2028\u202eb";
        var losses = ClientLosses.Between(
            await OfAsync("", ["roads: "], _ => ["id", Name]),
            await OfAsync("", ["roads: "], _ => ["id"])
        );

        Assert.Equal(Name, Assert.Single(losses).Name);
        Assert.Contains(@"a\u001B[31m\u000A\u2028\u202Eb", Lines(losses)[^1], StringComparison.Ordinal);
        Assert.DoesNotContain(ClientLosses.Describe(losses), c => c is '\u001b' or '\u2028' or '\u202e');
    }

    private static async Task<(Snapshot, Snapshot)> LargeAsync(int layers)
    {
        string[] Of(string body) => [.. Enumerable.Range(0, layers).Select(i => $"l{i}: {body}")];
        const string Access = "access: { public: map, city: all, portal: all }";
        return (
            await OfAsync("city, portal", Of(Access)),
            await OfAsync("city, portal", Of(Access + ", properties: [id, name]"))
        );
    }

    /// <summary>Without the clock: 5,000 layers may allocate about 5 times what 1,000 do, not 25 times.</summary>
    [Fact]
    public async Task The_work_grows_with_the_number_of_layers_and_not_with_its_square()
    {
        static long Allocated((Snapshot Before, Snapshot After) pair)
        {
            var start = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(pair.Before.InOrder.Length, ClientLosses.Between(pair.Before, pair.After).Length);
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }
        var (small, large) = (await LargeAsync(1000), await LargeAsync(5000));
        Allocated(small); // JIT and one-time tables are not counted

        Assert.InRange((double)Allocated(large) / Allocated(small), 0, 6.5);
    }

    [Fact(
        Skip = "Timing test: set MAPVOLT_TIMING=1 and run it alone in Release, see the summary of PerformanceTests.",
        SkipType = typeof(ComparisonPerformanceTests),
        SkipUnless = nameof(ComparisonPerformanceTests.TimingRequested)
    )]
    [Trait("Category", "Timing")]
    public async Task Five_thousand_layers_are_compared_in_under_200_ms()
    {
        var ((a, b), (before, after)) = (await LargeAsync(50), await LargeAsync(5000));
        ClientLosses.Between(a, b);
        var watch = Stopwatch.StartNew();
        var losses = ClientLosses.Between(before, after);
        Assert.Equal((5000, true), (losses.Length, watch.ElapsedMilliseconds < 200));
    }
}
