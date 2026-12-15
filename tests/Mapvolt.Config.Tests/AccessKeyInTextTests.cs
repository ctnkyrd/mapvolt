using System.Buffers.Text;
using static Mapvolt.Config.Tests.AccessErrorTests;

namespace Mapvolt.Config.Tests;

/// <summary>
/// The history keeps every text for ever, so a document with something of the form of an access key is refused,
/// wherever it stands: in a comment, a value, a name, a key that is not known. The form is <c>mvk1_</c> and 43
/// characters of base64url (<c>A-Z a-z 0-9 - _</c>). The error points at the first character of the prefix and never
/// repeats the key, in its text or in its path.
/// </summary>
[Trait("Package", "Access")]
public sealed class AccessKeyInTextTests
{
    /// <summary>The 43 characters after the prefix, made as a key is made: 32 random bytes in base64url.</summary>
    private static readonly string Body = Base64Url.EncodeToString(Bytes(7, 32));

    private static readonly string Key = "mvk1_" + Body;

    private static byte[] Bytes(int seed, int count)
    {
        var bytes = new byte[count];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>No error text and no path holds eight characters of the key in a row.</summary>
    internal static void HoldsNoKey(IEnumerable<ConfigurationError> errors, string body, string context)
    {
        foreach (var error in errors)
        {
            for (var i = 0; i + 8 <= body.Length; i++)
            {
                var piece = body.Substring(i, 8);
                Assert.False(
                    error.Message.Contains(piece, StringComparison.Ordinal)
                        || error.Path.Contains(piece, StringComparison.Ordinal),
                    $"An error repeats a part of the key ({piece}): {error} (path {error.Path}). {context}"
                );
            }
        }
    }

    private static void RefusedAt(string text, string marker, string after = "", string? body = null)
    {
        var at = Where(text, marker, after);
        var result = ConfigurationDocument.Parse(text);

        Assert.False(result.IsValid, $"A document with a key was accepted:\n{text}");
        Assert.True(
            result.Errors.Any(e => (e.Line, e.Column) == at && e.Message.Contains("revoke", StringComparison.Ordinal)),
            $"No error at line {at.Line}, column {at.Column} says to revoke the key. Errors:\n"
                + string.Join("\n", result.Errors)
        );
        HoldsNoKey(result.Errors, body ?? Body, text);
    }

    [Fact]
    public void The_key_of_these_tests_has_the_form_of_a_key()
    {
        Assert.Equal(48, Key.Length);
        Assert.Matches("^mvk1_[A-Za-z0-9_-]{43}$", Key);
        Assert.True(ConfigurationDocument.Parse(Valid).IsValid);
    }

    public static TheoryData<string, string> Places =>
        new()
        {
            // where the text stands, and the text before the key in that place
            { $"# {Key}\n" + Valid, "" },
            { Valid.Replace("table: t.roads", $"table: t.roads   # old key {Key}"), "# old key " },
            { Valid.Replace("table: t.roads", $"table: t.roads\n    title: Roads {Key}"), "title: Roads " },
            { Valid.Replace("table: t.roads", $"table: t.roads\n    title: \"{Key}\""), "title: \"" },
            { Valid.Replace("table: t.roads", $"table: t.roads\n    title: '{Key}'"), "title: '" },
            {
                Valid.Replace("table: t.roads", $"table: t.roads\n    abstract: |\n      Für das Amt\n      {Key}"),
                "Für das Amt\n      "
            },
            { Valid.Replace("table: t.roads", $"table: t.roads\n    title: Göller ve ılık su {Key}"), "ılık su " },
            { Valid.Replace("  roads:", $"  {Key}:"), "layers:\n  " }, // a valid layer name
            { Valid.Replace("  planning: {}", $"  planning: {{}}\n  {Key}: {{}}"), "planning: {}\n  " },
            { Valid.Replace("    access: { planning", $"    access: {{ {Key}: all, planning"), "access: { " },
            { Valid.Replace("    table: t.roads", $"    table: t.roads\n    {Key}: 1"), "t.roads\n    " }, // unknown key
            { Valid.Replace("source: city\n    table: t.roads", $"source: {Key}\n    table: t.roads"), "source: " },
            { Valid.Replace("env:CITY_DB", $"env:{Key}"), "env:" },
            { Valid + $"# {Key}", "" }, // the last line, without a line break
            { Valid.Replace("\n", "\r\n") + $"# {Key}\r\n", "" },
        };

    [Theory]
    [MemberData(nameof(Places))]
    public void A_key_is_refused_wherever_it_stands(string text, string before)
    {
        Assert.Contains(Key, text, StringComparison.Ordinal);

        RefusedAt(text, Key, before.Length == 0 ? "" : before);
    }

    [Fact]
    public void Each_key_of_the_text_has_its_error()
    {
        var second = "mvk1_" + Base64Url.EncodeToString(Bytes(8, 32));
        var text = $"# {Key}\n" + Valid.Replace("table: t.roads", $"table: t.roads # {second}");

        var errors = ConfigurationDocument.Parse(text).Errors;

        Assert.Contains(errors, e => (e.Line, e.Column) == Where(text, Key));
        Assert.Contains(errors, e => (e.Line, e.Column) == Where(text, second));
        HoldsNoKey(errors, Body, text);
        HoldsNoKey(errors, second[5..], text);
    }

    /// <summary>The operator learns of the key at once, also when the rest of the text cannot be read.</summary>
    [Fact]
    public void A_key_is_refused_also_in_a_text_that_is_no_valid_YAML()
    {
        var text = $"version: 1\nlayers: [\n# {Key}\n";

        RefusedAt(text, Key);
    }

    /// <summary>The stricter reading: the prefix in other letters, and a key glued to other characters.</summary>
    [Theory]
    [InlineData("MVK1_", "", "")]
    [InlineData("Mvk1_", "", "")]
    [InlineData("mvk1_", "x", "")]
    [InlineData("mvk1_", "", "AB")]
    [InlineData("mvk1_", "_", "-")]
    public void Something_of_the_form_of_a_key_is_refused(string prefix, string glueBefore, string glueAfter)
    {
        var key = prefix + Body;
        var text = Valid.Replace("table: t.roads", $"table: t.roads # {glueBefore}{key}{glueAfter}");

        RefusedAt(text, key);
    }

    /// <summary>A key written with YAML escapes is still in the history.</summary>
    [Fact]
    public void A_key_behind_escapes_of_a_quoted_text_is_refused_at_its_text()
    {
        var text = Valid.Replace("table: t.roads", $"table: t.roads\n    title: \"\\x6Dvk1_{Body}\"");

        RefusedAt(text, "\"\\x6D", "title: ");
    }

    /// <summary>Texts about keys are fine: the manual shows the prefix, and a shortened key is no key.</summary>
    [Theory]
    [InlineData("# Keys look like mvk1_... and never stand in this document.")]
    [InlineData("# mvk1_")]
    [InlineData("# mvk1_ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnop")] // 42 characters
    [InlineData("# mvk1_ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnop.")]
    [InlineData("# mvk1_ABCDEFGHIJKLMNOPQRS+UVWXYZabcdefghijklmnopq")] // a sign that base64url does not have
    public void A_text_that_only_looks_a_little_like_a_key_is_accepted(string comment)
    {
        var result = ConfigurationDocument.Parse(comment + "\n" + Valid);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
    }
}
