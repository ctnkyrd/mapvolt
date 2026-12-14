using System.Diagnostics;
using Mapvolt.Core;
using static Mapvolt.Config.Tests.RunningUnavailable;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>Cases that a review of the layers that stay off has added.</summary>
public sealed class RunningUnavailableCasesTests
{
    /// <summary>Only a column or a value that the running layer does not use is new. It needs a check that nobody can make.</summary>
    [Theory]
    [InlineData("{ class: b }", false)]
    [InlineData("{ name: a }", false)]
    [InlineData("{ class: null }", false)]
    [InlineData("{ class: a, lanes: 3 }", false)]
    [InlineData("{ class: { ne: a } }", true)]
    [InlineData("{ lanes: 2 }", true)]
    public async Task A_condition_that_asks_nothing_new_is_accepted(string condition, bool accepted)
    {
        static string Text(string when) => Head + Layer("lakes", body: Filled("#112233", when));
        var running = await RunningWith(Text("{ class: a, lanes: 2 }"), ("lakes", "dropped"));

        foreach (var now in new[] { "busy", "dropped" })
        {
            var result = await World(("lakes", now)).Compile(Text(condition), running);

            Assert.True(accepted == result.IsValid, $"{now}: {string.Join("\n", result.Errors)}");
        }
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("other columns")]
    public async Task Layers_of_every_kind_that_stay_off_change_no_default_colour(string now)
    {
        GeometryKind?[] kinds = [GeometryKind.Polygon, GeometryKind.Line, GeometryKind.Point, GeometryKind.Empty, null];
        GeometryKind? KindOf(LayerDefinition l) => kinds[int.Parse(l.Name[1..]) % kinds.Length];
        static Rgba? Colour(CompiledRule r) => r.Symbol?.Fill ?? r.Line?.Color;
        string[] names = [.. Enumerable.Range(0, 30).Select(i => $"l{i}")];
        (string, string)[] Off(string state) => [.. names.Where((_, i) => i % 3 == 1).Select(n => (n, state))];
        var text = Head + string.Concat(names.Select(n => Layer(n, body: "    key: id\n")));
        var running = await RunningWith(text, Off("busy"));
        var normal = new SilentSourceWorld { Answer = l => Facts(RowsNow) with { OnlyKind = KindOf(l) } };
        var expected = (await normal.Compile(text, null)).Snapshot!.Layers;
        var world = World(Off(now));
        var answer = world.Answer;
        world.Answer = l => answer(l) with { OnlyKind = KindOf(l) };

        var snapshot = (await world.Accepted(text, running)).Snapshot!;

        Assert.Equal(10, snapshot.Unavailable.Length);
        Assert.All(snapshot.InOrder, l => Assert.Equal(Dump(expected[l.Definition.Name].Styles), Dump(l.Styles)));
        Assert.All(snapshot.Unavailable, l =>
            Assert.Equal(Colour(expected[l.Definition.Name].Styles[0].Rules[0]), Colour(l.Styles[0].Rules[0]))
        );
    }

    [Theory]
    [InlineData(ErrorKind.SourceUnavailable)]
    [InlineData(ErrorKind.Busy)]
    public async Task A_cancel_that_the_source_reports_as_silence_leaves_no_layer_off(ErrorKind kind)
    {
        var text = Head + Layer("lakes");
        var running = await RunningWith(text, ("lakes", "dropped"));
        using var cts = new CancellationTokenSource();
        var world = new SilentSourceWorld
        {
            Silence = _ =>
            {
                cts.Cancel();
                return kind;
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.Compile(text, running, ct: cts.Token));
    }

    [Fact]
    public async Task An_unexpected_exception_is_no_reason_to_stay_off()
    {
        var text = Head + Layer("lakes") + Layer("fields", "land");
        var running = await RunningWith(text, ("lakes", "dropped"), ("fields", "busy"));
        var world = World(("fields", "busy"));
        world.Answer = _ => throw new InvalidOperationException("a bug");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => world.Compile(text, running));

        Assert.Equal("a bug", thrown.Message);
    }

    /// <summary>The list of warnings ends at 100. A layer that only waits for its source must not push out a lost table.</summary>
    [Fact]
    public async Task Many_layers_that_wait_for_a_source_do_not_hide_a_table_that_is_gone()
    {
        string[] names = [.. Enumerable.Range(0, 130).Select(i => $"l{i:000}")];
        var text = Head + string.Concat(names.Select(n => Layer(n))) + Layer("fields", "land");
        var running = await RunningWith(text, [.. names.Append("fields").Select(n => (n, "dropped"))]);

        var result = await World([.. names.Select(n => (n, "busy")), ("fields", "dropped")]).Accepted(text, running);

        Assert.Contains(result.Warnings, w => w.Message == "layers.fields: Table t.fields does not exist.");
        Assert.Contains(result.Warnings, w => w.Path == "sources.city");
    }

    /// <summary>Comparing each value with each other one took 12 s [measured]. Runs only on request, as in <see cref="PerformanceTests"/>.</summary>
    [Fact(
        Skip = "Timing test: set MAPVOLT_TIMING=1 and run it alone in Release, see the summary of PerformanceTests.",
        SkipType = typeof(PerformanceTests),
        SkipUnless = nameof(PerformanceTests.TimingRequested)
    )]
    [Trait("Category", "Timing")]
    public async Task A_layer_with_100_000_values_whose_table_is_gone_takes_less_than_two_seconds()
    {
        var rules = Enumerable
            .Range(0, 100)
            .Select(rule =>
                $"          - {{ fill: \"#ffffff\", when: {{ class: [{string.Join(", ", Enumerable.Range(rule * 1000, 1000).Select(v => $"v{v}"))}] }} }}\n"
            );
        var text = Head + Layer("lakes", body: "    styles:\n      default:\n        rules:\n" + string.Concat(rules));
        var running = await Running(text);
        var watch = Stopwatch.StartNew();

        var result = await World(("lakes", "dropped")).Compile(text, running);

        Assert.False(result.IsValid);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{watch.Elapsed}"); // [target], with the parser
    }
}
