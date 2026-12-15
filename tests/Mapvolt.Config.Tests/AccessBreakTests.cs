using System.Buffers.Text;
using static Mapvolt.Config.Tests.AccessErrorTests;

namespace Mapvolt.Config.Tests;

/// <summary>What review tried after the reader of clients and access was built.</summary>
[Trait("Package", "Access")]
public sealed class AccessBreakTests
{
    private static readonly string Body = Base64Url.EncodeToString(
        Enumerable.Range(0, 32).Select(i => (byte)(i * 7 + 3)).ToArray()
    );
    private static readonly string Key = "mvk1_" + Body;

    private static string Roads(string access) =>
        Document("{ planning: {} }", $"  roads:\n    source: city\n    table: t.roads\n    access: {access}\n");

    /// <summary>Every way of YAML to say a thing twice or by reference is refused, so none can add public unseen.</summary>
    [Theory]
    [InlineData("{ <<: { public: all }, planning: map }")]
    [InlineData("&a { public: all }")]
    [InlineData("!!map { public: all }")]
    [InlineData("{ planning: map }\n    access: { public: all }")]
    [InlineData("{ planning: map }\n    \"access\": { public: all }")]
    [InlineData("{ planning: map, planning: all }")]
    [InlineData("{ public }")]
    [InlineData("{ \"public \": all }")]
    [InlineData("{ \"pub\\u200Blic\": all }")]
    [InlineData("{ public: \"all\" }")]
    public void No_spelling_of_YAML_makes_a_layer_public_unseen(string access)
    {
        var result = ConfigurationDocument.Parse(Roads(access));

        Assert.False(result.IsValid, $"accepted: {access}");
    }

    /// <summary>The key error is found first, so no number of other mistakes hides the advice to revoke.</summary>
    [Theory]
    [InlineData("x{0}: *a\n")]
    [InlineData("version: 1\n")]
    [InlineData("y{0}: &b{0} 1\n")]
    public void The_key_error_is_not_lost_behind_100_other_errors(string line)
    {
        var text = string.Concat(Enumerable.Range(0, 120).Select(i => string.Format(line, i))) + $"# {Key}\n" + Valid;

        var errors = ConfigurationDocument.Parse(text).Errors;

        Assert.Contains(errors, e => e.Message.Contains("revoke", StringComparison.Ordinal));
    }

    /// <summary>YAML also breaks lines at a lone CR, as old Mac editors write; the place must be YAML's place.</summary>
    [Fact]
    public void A_key_in_a_text_with_lone_CR_line_breaks_is_found_at_its_line()
    {
        var text = ($"# x\n# {Key}\n" + Valid).Replace("\n", "\r", StringComparison.Ordinal);

        var errors = ConfigurationDocument.Parse(text).Errors;

        Assert.Contains(errors, e =>
            (e.Line, e.Column) == (2, 3) && e.Message.Contains("revoke", StringComparison.Ordinal)
        );
    }

    /// <summary>
    /// A line break of YAML is CR LF, CR or LF (YAML 1.2, production b-break), so LF CR is two breaks and so is
    /// CR CR LF. The lines before the key are counted by hand.
    /// </summary>
    [Theory]
    [InlineData("# x\r# y\r", 3)]
    [InlineData("# x\r\n# y\r", 3)]
    [InlineData("# x\r# y\n", 3)]
    [InlineData("# x\n\r", 3)]
    [InlineData("# x\r\r\n", 3)]
    public void A_key_after_mixed_line_breaks_is_found_at_the_line_YAML_counts(string before, int line)
    {
        var text = before + $"# {Key}\n" + Valid;

        var errors = ConfigurationDocument.Parse(text).Errors;

        Assert.Contains(errors, e =>
            (e.Line, e.Column) == (line, 3) && e.Message.Contains("revoke", StringComparison.Ordinal)
        );
    }
}
