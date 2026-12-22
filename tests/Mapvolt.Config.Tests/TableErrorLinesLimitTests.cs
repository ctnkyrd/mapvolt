using Mapvolt.Core;
using static Mapvolt.Config.Tests.ActiveDocument;
using static Mapvolt.Config.Tests.SilentSourceWorld;
using static Mapvolt.Config.Tests.TableErrorLinesTests;

namespace Mapvolt.Config.Tests;

/// <summary>The lines about the errors of tables when there are many layers, many causes, long names or little time.</summary>
public sealed class TableErrorLinesLimitTests
{
    /// <summary>9 causes with many layers and 50 with one: the tenth line has the first of the 50, the last line the rest.</summary>
    [Fact]
    public async Task After_ten_causes_the_other_layers_are_one_line()
    {
        var many = Enumerable.Range(0, 4950).Select(i => ($"m{i:0000}", $"cause {i % 9}."));
        var single = Names("s", 50).Select(n => (n, $"cause of {n}."));

        var lines = await LinesAsync(many.Concat(single));

        Assert.Equal(11, lines.Length);
        Assert.Equal(
            "sources.city: 5,000 layers are unavailable. Source city, layer m0000: cause 0. 549 more layers have the "
                + $"same error: {string.Join(", ", Enumerable.Range(1, 10).Select(i => $"m{i * 9:0000}"))} and 539 others.{Again}",
            lines[0]
        );
        Assert.Equal("sources.city: Source city, layer s01: cause of s01.", lines[9]);
        Assert.Equal(
            $"sources.city: 49 more layers have other errors: {string.Join(", ", Names("s", 10, from: 2))} and 39 others.",
            lines[10]
        );
    }

    /// <summary>A document cannot hold a name with a control character. A long name is shown whole.</summary>
    [Fact]
    public async Task A_name_of_100_letters_is_whole_and_one_name_inside_another_is_no_mistake()
    {
        var name = new string('x', 100);

        Assert.Equal(
            [
                $"sources.city: 3 layers are unavailable. Source city, layer {name}: {Zero} 2 more layers have the same "
                    + $"error: {name}-1 and {name}_1.{Again}",
            ],
            await LinesAsync([(name, Zero), ($"{name}-1", Zero), ($"{name}_1", Zero)])
        );
        Assert.False(ConfigurationDocument.Parse(Head + Layer("\"a\\tb\"")).IsValid);
    }

    /// <summary>
    /// The first question fails. Seven others run beside it, so the ninth is asked only when the failure is noted, and
    /// then the round ends.
    /// </summary>
    [Fact]
    public async Task Layers_that_the_round_did_not_reach_are_counted_apart()
    {
        var (clock, questions, failed) = (new ManualClock(), 0, "");
        var world = new SilentSourceWorld
        {
            Delay = l =>
            {
                var number = Interlocked.Increment(ref questions);
                if (number == 1)
                {
                    failed = l.Name;
                }

                clock.Advance(TimeSpan.FromSeconds(number == 9 ? 30 : 0));
                return number == 1 ? TimeSpan.Zero : TimeSpan.FromDays(1);
            },
            Answer = l => throw Failure(l, Zero),
        };

        var result = await world.CompileActive(
            Head + string.Concat(Names("a", 1500).Select(n => Layer(n))),
            known: null,
            time: clock
        );

        Assert.Equal(
            $"sources.city: 1,500 layers are unavailable. Source city, layer {failed}: {Zero} 1,499 more layers were not "
                + $"checked in time.{Again}",
            Assert.Single(result.Warnings).Message
        );
        Assert.All(result.Snapshot.Unavailable, l => Assert.Equal(TableSilent, l.Reason));
    }

    [Fact]
    public async Task One_layer_after_ten_causes_has_another_error()
    {
        var lines = await LinesAsync(Names("a", 11).Select(n => (n, $"cause of {n}.")));

        Assert.Equal(11, lines.Length);
        Assert.Equal("sources.city: 1 more layer has another error: a11.", lines[10]);
    }

    /// <summary>132 lines for a list that ends at 100: only further causes are left out, and the list says so.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_first_line_of_every_source_comes_before_the_limit(bool isRunning)
    {
        string[] sources = [.. "abcdefghijkl".Select(c => $"s{c}")];
        var layers = sources.SelectMany(s => Names($"{s}_", 11)).ToArray();
        var text =
            $"version: 1\nsources:\n{string.Concat(sources.Select(s => $"  {s}: {{ type: postgis, connection: env:DB }}\n"))}"
            + $"layers:\n{string.Concat(layers.Select(n => $"  {n}: {{ source: {n[..2]}, table: t.x }}\n"))}";
        var world = new SilentSourceWorld { Answer = l => throw Failure(l, $"cause of {l.Name}.") };

        var warnings = isRunning
            ? (
                await world.Compile(
                    text,
                    await RunningUnavailable.RunningWith(text, [.. layers.Select(n => (n, "dropped"))])
                )
            ).Warnings
            : (await world.CompileActive(text, known: null)).Warnings;

        Assert.Equal(101, warnings.Length);
        Assert.StartsWith("More than 100 ", warnings[^1].Message, StringComparison.Ordinal);
        Assert.All(sources, s =>
            Assert.StartsWith(
                $"sources.{s}: 11 layers are unavailable. Source {s}, layer {s}_01: cause of {s}_01.",
                warnings.First(w => w.Path == $"sources.{s}").Message,
                StringComparison.Ordinal
            )
        );
    }
}
