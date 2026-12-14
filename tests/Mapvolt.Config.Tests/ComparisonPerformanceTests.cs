using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Mapvolt.Config.Tests;

/// <summary>A comparison of large documents.</summary>
[Trait("Package", "Comparison")]
public sealed class ComparisonPerformanceTests
{
    /// <summary>Layers with two styles and five rules. In the second document each has another colour in one rule.</summary>
    private static (ConfigurationDocument Before, ConfigurationDocument After) Build(int layers)
    {
        var text = new StringBuilder(ComparisonDocs.Head + "layers:\n");
        for (var i = 0; i < layers; i++)
        {
            text.Append(
                CultureInfo.InvariantCulture,
                $$"""
                  layer_{{i}}:
                    title: Katman {{i}} ığüşöç
                    source: city
                    table: s{{i % 50}}.t{{i}}
                    filter: { active: true }
                    styles:
                      default:
                        rules:
                          - when: { class: [a, b, c] }
                            stroke: { color: "#f0a050", width: 3, casing: { color: "#804010", width: 1 } }
                          - when: { lanes: { gte: 2, lt: 5 } }
                            stroke: { color: "#a06060", width: 1, dash: [4, 3] }
                          - fill: "#b08060"
                      outline:
                        rules:
                          - when: { class: d }
                            stroke: { color: "#604020", width: 1 }
                          - stroke: { color: "#604020", width: 2 }

                """
            );
        }

        var before = text.ToString();
        return (
            ComparisonDocs.Parse(before),
            ComparisonDocs.Parse(before.Replace("#a06060", "#a06061", StringComparison.Ordinal))
        );
    }

    /// <summary>
    /// Does not depend on the clock: 5,000 layers may allocate about 5 times what 1,000 do, not 25 times. An
    /// accidental square that allocates shows here, also on a busy machine.
    /// </summary>
    [Fact]
    public void The_work_grows_linearly_with_the_number_of_layers()
    {
        static long Allocated((ConfigurationDocument Before, ConfigurationDocument After) pair)
        {
            var start = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(pair.After.Layers.Length, DocumentComparison.Compare(pair.Before, pair.After).Length);
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }

        var (small, large) = (Build(1000), Build(5000));
        Allocated(small); // JIT and one-time tables are not counted

        var (few, many) = (Allocated(small), Allocated(large));

        Assert.True(
            many < few * 6.5,
            $"5,000 layers allocated {many:N0} bytes and 1,000 layers {few:N0}: ratio {(double)many / few:N2}, expected about 5."
        );
    }

    /// <summary>
    /// A style may hold 1,000 rules. In each case all rules share something, so every rule has 1,000 possible partners:
    /// one value, the whole look, or the condition. Ten times the rules may allocate about ten times as much. The limit
    /// of five seconds is no target: it takes some milliseconds, and the limit only stops a step that looks at
    /// every combination.
    /// </summary>
    [Theory]
    [InlineData(
        "one value",
        "{ when: { c: <i>1 }, fill: \"#<x>\", stroke: { color: \"#604020\" } }",
        "{ when: { c: <i>2 }, fill: \"#f<x5>\", stroke: { color: \"#604020\" } }"
    )]
    [InlineData("the look", "{ when: { c: <i>1 }, fill: \"#604020\" }", "{ when: { c: <i>2 }, fill: \"#604020\" }")]
    [InlineData("no condition", "{ fill: \"#<x>\" }", "{ fill: \"#f<x5>\" }")]
    public void A_thousand_rules_that_share_something_are_compared_quickly(string what, string before, string after)
    {
        static string[] Some(int count, string rule) =>
            [
                .. Enumerable
                    .Range(0, count)
                    .Select(i =>
                        rule.Replace("<i>", $"{i}", StringComparison.Ordinal)
                            .Replace("<x>", $"{i:x6}", StringComparison.Ordinal)
                            .Replace("<x5>", $"{i:x5}", StringComparison.Ordinal)
                    ),
            ];

        long Allocated(int count)
        {
            var a = ComparisonDocs.Parse(ComparisonDocs.Rules(Some(count, before)));
            var b = ComparisonDocs.Parse(ComparisonDocs.Rules(Some(count, after)));
            var start = GC.GetAllocatedBytesForCurrentThread();
            var watch = Stopwatch.StartNew();
            var changes = DocumentComparison.Compare(a, b);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{what}: {count} rules took {watch.Elapsed}");
            Assert.True(changes.Length >= count, $"{what}: {changes.Length} changes for {count} rules");
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }

        Allocated(100); // JIT and one-time tables are not counted
        var (few, many) = (Allocated(100), Allocated(1000));

        Assert.True(many < few * 14, $"{what}: 1,000 rules allocated {many:N0} bytes and 100 rules {few:N0}.");
    }

    public static bool TimingRequested => Environment.GetEnvironmentVariable("MAPVOLT_TIMING") == "1";

    /// <summary>
    /// The time limit. It depends on the clock, so it runs only on request, alone, in Release, like the other
    /// timing test of this project. The first call is not counted, because it holds the JIT.
    /// </summary>
    [Fact(
        Skip = "Timing test: set MAPVOLT_TIMING=1 and run it alone in Release, see the summary of PerformanceTests.",
        SkipUnless = nameof(TimingRequested)
    )]
    [Trait("Category", "Timing")]
    public void Five_thousand_layers_with_one_change_each_are_compared_in_under_200_ms()
    {
        var (before, after) = Build(5000);
        var small = Build(50);
        DocumentComparison.Compare(small.Before, small.After);

        var watch = Stopwatch.StartNew();
        var changes = DocumentComparison.Compare(before, after);
        var time = watch.Elapsed;

        var message = $"5,000 layers with one change each: compared in {time.TotalMilliseconds:N0} ms";
        Console.WriteLine(message);
        TestContext.Current.SendDiagnosticMessage(message);
        Assert.Equal(5000, changes.Length);
        Assert.True(time < TimeSpan.FromMilliseconds(200), message);
    }
}
