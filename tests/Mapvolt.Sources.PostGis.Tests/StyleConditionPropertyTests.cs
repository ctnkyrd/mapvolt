using System.Collections.Immutable;
using System.Globalization;
using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Whatever a style condition is, either the inspection refuses it or every map can build it. A map never finds a
/// condition that the inspection let through. The conditions are random over all columns, kinds and values, from a
/// fixed seed, so a failure comes back on the next run.
/// </summary>
public sealed class StyleConditionPropertyTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const int Seed = 20_261_220;
    private const int Conditions = 200;

    private static readonly string[] _columns =
    [
        "id",
        "kind",
        "code",
        "address",
        "flag",
        "r",
        "t",
        "name",
        "geom",
        "nope",
    ];

    private static readonly object[] _values =
    [
        "a",
        "b",
        "",
        "İzmir",
        "not-a-uuid",
        "a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11",
        "10.0.0.1",
        "2024-05-31",
        "2024-05-31T13:30:00",
        "2024-05-31T13:30:00Z",
        "13:30:00",
        "1.5",
        "1e39",
        "a\0b",
        "\ud800",
        0L,
        1L,
        -1L,
        long.MaxValue,
        long.MinValue,
        0.5,
        1e39,
        -1e-50,
        double.NaN,
        double.PositiveInfinity,
        double.MaxValue,
        true,
        false,
    ];

    private static readonly string[] _patterns = ["a%", "%", "_", "İ%", "a\\", "a\\\\", ""];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync(
                $"DROP TABLE IF EXISTS {StyleConditionRefusalTests.Table}; DROP TYPE IF EXISTS reader_tests.styled_kind;"
            );
        }
    }

    [Fact]
    public async Task A_condition_the_inspection_accepts_is_built_by_every_map()
    {
        await StyleConditionRefusalTests.CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var random = new Random(Seed);
        output.WriteLine($"Seed {Seed}, {Conditions} conditions.");
        var (refused, built) = (0, 0);

        for (var i = 0; i < Conditions; i++)
        {
            var condition = Condition(random, depth: 0);
            var layer = StyleConditionRefusalTests.StyledWith(condition);
            var what = $"seed {Seed}, condition {i}: {Show(condition)}";
            LayerFacts facts;
            try
            {
                facts = await source.InspectAsync(layer, Ct);
            }
            catch (MapvoltException error) when (error.Kind == ErrorKind.InvalidParameter)
            {
                Assert.True(
                    error.Message.StartsWith(
                        "Layer styled, style default, rule 1: A condition is not valid: ",
                        StringComparison.Ordinal
                    ),
                    $"{what}: {error.Message}"
                );
                refused++;
                continue;
            }
            catch (Exception error)
            {
                Assert.Fail($"{what}: the inspection threw {error.GetType().Name}: {error.Message}");
                throw;
            }

            try
            {
                await Layers.ReadAsync(source, [StyleConditionRefusalTests.Map(layer, facts, condition)], ct: Ct);
            }
            catch (Exception error)
            {
                Assert.Fail(
                    $"{what}: accepted at inspection, but the map threw {error.GetType().Name}: {error.Message}"
                );
            }

            built++;
        }

        output.WriteLine($"{refused} refused at inspection, {built} built by a map.");
        Assert.True(
            refused >= 20 && built >= 20,
            $"only {refused} refused and {built} built, so this test shows little"
        );
    }

    private static RowFilter Condition(Random random, int depth)
    {
        var column = _columns[random.Next(_columns.Length)];
        var kind = random.Next(depth < 2 ? 9 : 6);
        return kind switch
        {
            0 or 1 => new Compare(column, (CompareOperator)random.Next(6), Value(random)),
            2 => new AnyOf(column, [.. Enumerable.Range(0, random.Next(4)).Select(_ => Value(random))]),
            3 => new IsNull(column),
            4 => new Like(column, _patterns[random.Next(_patterns.Length)], random.Next(2) == 0),
            5 => new Compare(column, CompareOperator.Equal, Value(random)),
            6 => new AllOf(Items(random, depth)),
            7 => new Or(Items(random, depth)),
            _ => new Not(Condition(random, depth + 1)),
        };
    }

    private static ImmutableArray<RowFilter> Items(Random random, int depth) =>
        [.. Enumerable.Range(0, random.Next(4)).Select(_ => Condition(random, depth + 1))];

    private static object Value(Random random) => _values[random.Next(_values.Length)];

    private static string Show(RowFilter condition) =>
        condition switch
        {
            Compare c => $"{c.Column} {c.Operator} {Shown(c.Value)}",
            AnyOf a => $"{a.Column} in [{string.Join(", ", a.Values.Select(Shown))}]",
            IsNull n => $"{n.Column} is null",
            Like l => $"{l.Column} like {Shown(l.Pattern)}{(l.MatchCase ? "" : " ignoring case")}",
            AllOf all => $"all({string.Join("; ", all.Items.Select(Show))})",
            Or any => $"any({string.Join("; ", any.Items.Select(Show))})",
            Not not => $"not({Show(not.Item)})",
            _ => condition.GetType().Name,
        };

    private static string Shown(object value) =>
        value switch
        {
            string text =>
                $"\"{string.Concat(text.Select(c => char.IsControl(c) || char.IsSurrogate(c) ? $"\\u{(int)c:x4}" : $"{c}"))}\"",
            IFormattable number => $"{number.ToString(null, CultureInfo.InvariantCulture)} ({value.GetType().Name})",
            _ => $"{value}",
        };
}
