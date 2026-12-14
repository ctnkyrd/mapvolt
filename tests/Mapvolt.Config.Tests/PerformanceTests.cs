using System.Diagnostics;
using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

public sealed class PerformanceTests
{
    private static (string Text, FakeSource Source) Build(int layers)
    {
        var text = new StringBuilder(
            "version: 1\nsources:\n  city: { type: postgis, connection: \"env:CITY_DB\" }\nlayers:\n"
        );
        var source = new FakeSource();
        for (var i = 0; i < layers; i++)
        {
            text.Append(
                $$"""
                  layer_{{i}}:
                    title: Katman {{i}} ığüşöç
                    source: city
                    table: s{{i % 50}}.t{{i}}
                    key: id
                    filter: { active: true }
                    styles:
                      default:
                        rules:
                          - when: { class: [a, b, c] }
                            stroke: { color: "#f0a050", width: 3, casing: { color: "#804010", width: 1 } }
                          - when: { lanes: { gte: 2, lt: 5 } }
                            scale: { to: 10000 }
                            stroke: { color: "#a06060", width: 1, dash: [4, 3] }
                          - fill: "#b08060"
                            stroke: { color: "#604020", width: 1 }

                """
            );
            source.AddTable(
                $"s{i % 50}.t{i}",
                ("id", AttributeType.Int64),
                ("active", AttributeType.Boolean),
                ("class", AttributeType.Text),
                ("lanes", AttributeType.Int32)
            );
        }

        return (text.ToString(), source);
    }

    private static async Task<(CompileResult Result, TimeSpan Parse, TimeSpan Total)> Run(
        string text,
        FakeSource source
    )
    {
        var watch = Stopwatch.StartNew();
        var parsed = ConfigurationDocument.Parse(text);
        var parseTime = watch.Elapsed;
        Assert.True(parsed.IsValid, string.Join("\n", parsed.Errors.Take(5)));
        var result = await SnapshotCompiler.CompileAsync(
            parsed.Document,
            1,
            new FakeSources(source),
            new FakeProjection(),
            TestContext.Current.CancellationToken
        );
        return (result, parseTime, watch.Elapsed);
    }

    /// <summary>
    /// Does not depend on the clock: 5,000 layers may allocate about 5 times what 1,000 layers do, not 25 times.
    /// An accidental square in parse, digest or compile shows here, also on a busy machine.
    /// </summary>
    [Fact]
    public async Task The_work_grows_linearly_with_the_number_of_layers()
    {
        var small = Build(1000);
        var large = Build(5000);
        await Run(Build(100).Text, Build(100).Source); // JIT and one-time tables are not counted

        var before = GC.GetTotalAllocatedBytes(precise: true);
        await Run(small.Text, small.Source);
        var smallBytes = GC.GetTotalAllocatedBytes(precise: true) - before;

        before = GC.GetTotalAllocatedBytes(precise: true);
        var (result, _, _) = await Run(large.Text, large.Source);
        var largeBytes = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.True(result.IsValid, string.Join("\n", result.Errors.Take(5)));
        var ratio = (double)largeBytes / smallBytes;
        Assert.True(
            ratio is > 3 and < 6.5,
            $"5,000 layers allocated {largeBytes:N0} bytes and 1,000 layers {smallBytes:N0}: ratio {ratio:N2}, expected about 5."
        );
    }

    public static bool TimingRequested => Environment.GetEnvironmentVariable("MAPVOLT_TIMING") == "1";

    /// <summary>
    /// The limit of the design (package 3). It depends on the clock, so it runs only on request, alone, in Release:
    /// <c>MAPVOLT_TIMING=1 dotnet test --project tests/Mapvolt.Config.Tests -c Release --filter-trait "Category=Timing"</c>
    /// </summary>
    [Fact(
        Skip = "Timing test: set MAPVOLT_TIMING=1 and run it alone in Release, see the summary of this class.",
        SkipUnless = nameof(TimingRequested)
    )]
    [Trait("Category", "Timing")]
    public async Task Five_thousand_layers_parse_and_compile_with_a_fake_source_in_under_two_seconds()
    {
        var (text, source) = Build(5000);

        var (result, parseTime, total) = await Run(text, source);

        var message =
            $"5,000 layers ({text.Length / 1024:N0} KB): parse {parseTime.TotalMilliseconds:N0} ms, parse and compile {total.TotalMilliseconds:N0} ms";
        Console.WriteLine(message);
        TestContext.Current.SendDiagnosticMessage(message);
        Assert.True(result.IsValid, string.Join("\n", result.Errors.Take(5)));
        Assert.Equal(5000, result.Snapshot.Layers.Count);
        Assert.True(total < TimeSpan.FromSeconds(2), message);
    }
}
