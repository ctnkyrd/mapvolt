using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

/// <summary>
/// A number in <c>when</c> or <c>filter</c> lies within ±7.9e28 and has at most 28 digits after the point, so that a
/// source can send it exactly. PostgreSQL would otherwise compare numeric as a double, and one row with 1e400 would end
/// every map of the layer.
/// </summary>
public sealed class ExactNumberTests
{
    private const string Head = "version: 1\nsources:\n  c: { type: postgis, connection: env:A }\nlayers:\n";

    private static FakeSource Source() =>
        new FakeSource().AddTable("t", ("n", AttributeType.Decimal), ("ratio", AttributeType.Double));

    private static string Filter(string condition) =>
        $"{Head}  parcels:\n    source: c\n    table: t\n    filter: {{ {condition} }}\n";

    private static string When(string condition) =>
        $"{Head}  parcels:\n    source: c\n    table: t\n    styles:\n      s:\n        rules:\n"
        + $"          - when: {{ {condition} }}\n            fill: \"#ffffff\"\n";

    /// <summary>The errors of reading and, if there are none, of compiling: either may find it.</summary>
    private static async Task<ConfigurationError[]> ErrorsAsync(string text)
    {
        var parsed = ConfigurationDocument.Parse(text);
        if (!parsed.IsValid)
        {
            return [.. parsed.Errors];
        }

        var result = await SnapshotCompiler.CompileAsync(
            parsed.Document,
            3,
            new FakeSources(Source()),
            new FakeProjection(),
            TestContext.Current.CancellationToken
        );
        return [.. result.Errors];
    }

    public static readonly TheoryData<string> Outside =
    [
        "1e29",
        "-1e29",
        "7.91e28",
        "100000000000000000000000000000",
        "1e-30",
        "-1e-30",
        "0.00000000000000000000000000001",
        "0.12345678901234567890123456789",
        "1e300",
    ];

    public static readonly TheoryData<string> Inside =
    [
        "7.9e28",
        "-7.9e28",
        "79000000000000000000000000000",
        "1e-28",
        "0.0000000000000000000000000001",
        "0.1234567890123456789012345678",
        "0",
        "-0.0",
        "12.5",
    ];

    [Theory]
    [MemberData(nameof(Outside))]
    public async Task A_number_that_a_source_cannot_send_exactly_is_refused_with_layer_and_value(string number)
    {
        foreach (
            var text in new[]
            {
                Filter($"n: {number}"),
                Filter($"n: [1, {number}]"),
                Filter($"n: {{ gte: 0, lt: {number} }}"),
                Filter($"ratio: {{ lt: {number} }}"), // the rule is about the number, whatever the column
                When($"n: {number}"),
                When($"n: [{number}, 2]"),
                When($"n: {{ ne: {number} }}"),
            }
        )
        {
            var errors = await ErrorsAsync(text);

            var error = Assert.Single(errors);
            Assert.Matches(@"\blayers?[ .]parcels\b", error.Message);
            Assert.Contains(number, error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(Inside))]
    public async Task A_number_at_the_limits_is_accepted(string number)
    {
        foreach (
            var text in new[]
            {
                Filter($"n: {number}"),
                Filter($"n: [1, {number}]"),
                Filter($"n: {{ lt: {number} }}"),
                When($"n: {number}"),
                When($"ratio: {{ gte: {number} }}"),
            }
        )
        {
            Assert.Empty(await ErrorsAsync(text));
        }
    }
}
