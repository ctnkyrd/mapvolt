using static Mapvolt.Config.Tests.ComparisonDocs;

namespace Mapvolt.Config.Tests;

/// <summary>
/// In .NET the end <c>$</c> of a pattern also matches before a last line break. A value in double quotes can hold one,
/// so a layer called "b" and a line break was accepted. Such a value is refused, like any other wrong one.
/// </summary>
public sealed class ScalarEndTests
{
    private const string Source = "version: 1\nsources: { city: { type: postgis, connection: \"env:A\" } }\n";

    private static string Layer(string body) => $"{Source}layers: {{ a: {{ source: city, table: t, {body} }} }}\n";

    private static string Rule(string body) => Layer($"styles: {{ default: {{ rules: [{{ {body} }}] }} }}");

    /// <summary>Where the value stands, with a place for what comes after it.</summary>
    public static TheoryData<string, string> Places() =>
        new()
        {
            { "name of a layer", Source + "layers: { \"b?\": { source: city, table: t } }\n" },
            { "name of a source", "version: 1\nsources: { \"b?\": { type: postgis, connection: \"env:A\" } }\n" },
            { "name of a style", Layer("styles: { \"b?\": { rules: [{ fill: \"#aa0000\" }] } }") },
            { "environment variable", "version: 1\nsources: { b: { type: postgis, connection: \"env:A?\" } }\n" },
            { "file", "version: 1\nsources: { b: { type: postgis, connection: \"file:/run/a?\" } }\n" },
            { "colour", Rule("fill: \"#aa0000?\"") },
            { "colour with alpha", Rule("fill: \"#aa000080?\"") },
            { "duration of the server", "version: 1\nlimits: { deadline: \"10s?\" }\n" },
            { "duration of a layer", Layer("refresh: \"6h?\"") },
            { "size with a unit", "version: 1\nlimits: { waiting_bytes: \"128MB?\" }\n" },
            { "size without a unit", "version: 1\nlimits: { waiting_bytes: \"4096?\" }\n" },
            { "coordinate system", "version: 1\nserver: { crs: [\"EPSG:5254?\"] }\n" },
            { "origin", "version: 1\nserver: { cors: [\"https://a.org?\"] }\n" },
        };

    [Theory]
    [MemberData(nameof(Places))]
    public void A_value_with_a_last_line_break_is_refused(string what, string text)
    {
        Assert.True(
            ConfigurationDocument.Parse(text.Replace("?", "", StringComparison.Ordinal)).IsValid,
            $"{what}: the document without a line break should be valid"
        );

        foreach (var end in new[] { "\\n", "\\r\\n", "\\r", "\\n\\n" })
        {
            var result = ConfigurationDocument.Parse(text.Replace("?", end, StringComparison.Ordinal));

            Assert.False(result.IsValid, $"{what} with {end} at its end was accepted");
            Assert.DoesNotContain(result.Errors, e => e.Message.Any(char.IsControl));
        }
    }

    /// <summary>A number in quotes is text in YAML, so it is refused where a number is needed, with or without a break.</summary>
    [Theory]
    [InlineData("srid: ?")]
    [InlineData("extent: [0, 0, 1, ?]")]
    [InlineData("overview: { finest: ? }")]
    [InlineData("styles: { default: { opacity: ?, rules: [{ fill: \"#aa0000\" }] } }")]
    public void A_number_with_a_last_line_break_is_refused(string body)
    {
        Assert.True(ConfigurationDocument.Parse(Layer(body.Replace('?', '1'))).IsValid);

        var written = Layer(body.Replace("?", "\"1\\n\"", StringComparison.Ordinal));
        Assert.False(ConfigurationDocument.Parse(written).IsValid);
    }

    /// <summary>The reader never makes such a node today. The classification must not depend on that.</summary>
    [Theory]
    [InlineData("5\n")]
    [InlineData("-5\n")]
    [InlineData("1.5\n")]
    [InlineData("1e3\n")]
    public void A_plain_scalar_with_a_last_line_break_is_text(string value) =>
        Assert.Equal(
            ScalarKind.Text,
            Scalars.Classify(new ScalarNode(new Position(1, 1), value, false, false), out _, out _, out _)
        );

    /// <summary>The value of a condition is free text: a line break belongs to it, and the comparison escapes it.</summary>
    [Fact]
    public void The_value_of_a_condition_may_end_with_a_line_break()
    {
        var changes = Compare(Layer("filter: { c: \"5\" }"), Layer("filter: { c: \"5\\n\" }"));

        Assert.Contains("5\\u000A", Assert.Single(changes).After);
    }
}
