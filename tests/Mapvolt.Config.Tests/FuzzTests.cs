using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

/// <summary>
/// Foreign input: the document. 1,000 documents are made from the example by random damage. Each gives either
/// errors with a position, or a valid document, and never another exception. The seed is fixed, so a failure can be
/// repeated: the test names the number of the document.
/// </summary>
public sealed class FuzzTests
{
    private const int Seed = 20261213;
    private const int Documents = 1000;
    private const string Secret = "SECRETMARK";

    private static readonly string[] Pieces =
    [
        "{",
        "}",
        "[",
        "]",
        ":",
        ": ",
        ",",
        "\"",
        "'",
        "#",
        "&a",
        "*a",
        "!!str ",
        "!x ",
        "- ",
        "? ",
        "|",
        ">",
        "%",
        "@",
        "`",
        "\t",
        "\r",
        "\0",
        "\u0001",
        "---",
        "...",
        "<<: ",
        "~",
        "null",
        "true",
        "yes",
        "1e999",
        "-0",
        "99999999999999999999",
        "0x10",
        ".inf",
        ".nan",
        "\"\"",
        "''",
        "İ",
        "ş",
        "\ud83d\ude00",
        "\ud800",
        "\u202e",
        "env:X",
        "file:/x",
        "#ff00",
        "10x",
        "-5s",
    ];

    private static readonly string[] Values =
    [
        "",
        "~",
        "null",
        "true",
        "false",
        "0",
        "-1",
        "1.5",
        "1e308",
        "99999999999999999999",
        "[]",
        "{}",
        "[[]]",
        "{a: b}",
        "[1, 2]",
        "\"\"",
        "\"a b\"",
        "'it''s'",
        "\"\\u0000\"",
        "#d05040",
        "\"#d05040\"",
        "\"#d0504\"",
        "10s",
        "128MB",
        "-3",
        "NaN",
        ".nan",
        "Password=" + Secret,
        "\"Host=h;Password=" + Secret + "\"",
        "env:",
        "env:A B",
        "file:",
        "file:relative",
        "https://x@y",
        "ftp://a",
        "çankaya",
        "İstanbul",
        "\ud83d\ude00",
        new string('x', 5000),
        "[" + string.Join(",", Enumerable.Repeat("1", 300)) + "]",
    ];

    internal static string Mutate(Random random, string text)
    {
        var lines = text.Split('\n').ToList();
        var steps = 1 + random.Next(4);
        for (var step = 0; step < steps; step++)
        {
            var line = random.Next(lines.Count);
            switch (random.Next(12))
            {
                case 0: // delete a line
                    lines.RemoveAt(line);
                    break;
                case 1: // duplicate a line
                    lines.Insert(line, lines[line]);
                    break;
                case 2: // swap two lines
                {
                    var other = random.Next(lines.Count);
                    (lines[line], lines[other]) = (lines[other], lines[line]);
                    break;
                }
                case 3: // damage a character
                    if (lines[line].Length > 0)
                    {
                        var at = random.Next(lines[line].Length);
                        lines[line] = lines[line].Remove(at, 1).Insert(at, Pieces[random.Next(Pieces.Length)]);
                    }

                    break;
                case 4: // insert a piece
                {
                    var at = random.Next(lines[line].Length + 1);
                    lines[line] = lines[line].Insert(at, Pieces[random.Next(Pieces.Length)]);
                    break;
                }
                case 5: // change the indent
                    lines[line] = random.Next(2) == 0 ? "  " + lines[line] : lines[line].TrimStart();
                    break;
                case 6: // replace the value after a colon
                case 7:
                {
                    var colon = lines[line].IndexOf(": ", StringComparison.Ordinal);
                    if (colon >= 0)
                    {
                        lines[line] = lines[line][..(colon + 2)] + Values[random.Next(Values.Length)];
                    }

                    break;
                }
                case 8: // rename a key
                {
                    var colon = lines[line].IndexOf(':', StringComparison.Ordinal);
                    if (colon > 1)
                    {
                        lines[line] = lines[line]
                            .Insert(colon - 1, random.Next(2) == 0 ? "x" : "")
                            .Remove(Math.Max(0, colon - 2), 1);
                    }

                    break;
                }
                case 9: // cut the text here
                    lines.RemoveRange(line, lines.Count - line);
                    if (lines.Count == 0)
                    {
                        lines.Add("");
                    }

                    break;
                case 10: // cut a line in the middle
                    lines[line] = lines[line][..random.Next(lines[line].Length + 1)];
                    break;
                default: // put a secret where a reference should be
                    lines[line] = lines[line]
                        .Replace("env:CITY_DB", "postgres://u:" + Secret + "@h/db", StringComparison.Ordinal);
                    break;
            }

            if (lines.Count == 0)
            {
                lines.Add("");
            }
        }

        return string.Join('\n', lines);
    }

    [Fact]
    public async Task One_thousand_damaged_documents_give_errors_with_positions_or_a_valid_document_and_nothing_else()
    {
        var random = new Random(Seed);
        var source = FakeSource.ForExample();
        var valid = 0;
        var invalid = 0;
        var positions = new HashSet<(int, int)>();

        for (var number = 0; number < Documents; number++)
        {
            var text = Mutate(random, Example.Text);
            var context = $"document {number} (seed {Seed}):\n{text}";
            ParseResult result;
            try
            {
                result = ConfigurationDocument.Parse(text);
            }
            catch (Exception ex)
            {
                Assert.Fail($"{ex.GetType().Name} from Parse. {context}\n{ex}");
                return;
            }

            Assert.Equal(result.IsValid, result.Errors.IsEmpty);
            if (result.IsValid)
            {
                valid++;
                Assert.False(string.IsNullOrEmpty(result.Document.Digest), context);
                try
                {
                    var compiled = await SnapshotCompiler.CompileAsync(
                        result.Document,
                        1,
                        new FakeSources(source),
                        new FakeProjection(),
                        TestContext.Current.CancellationToken
                    );
                    Assert.Equal(compiled.IsValid, compiled.Errors.IsEmpty);
                    CheckErrors(compiled.Errors, text, context);
                }
                catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
                {
                    Assert.Fail($"{ex.GetType().Name} from CompileAsync. {context}\n{ex}");
                }

                continue;
            }

            invalid++;
            CheckErrors(result.Errors, text, context);
            foreach (var error in result.Errors)
            {
                positions.Add((error.Line, error.Column));
            }
        }

        // The test is only worth something if it reaches both sides and many places.
        Assert.InRange(invalid, 500, Documents);
        Assert.True(valid > 0, "no damaged document stayed valid");
        Assert.True(positions.Count > 100, $"only {positions.Count} different error positions were reached");
    }

    internal static void CheckErrors(IReadOnlyList<ConfigurationError> errors, string text, string context)
    {
        var lineCount = text.Split('\n').Length;
        ConfigurationError? previous = null;
        foreach (var error in errors)
        {
            Assert.True(error.Line >= 1 && error.Column >= 1, $"position {error.Line}:{error.Column} in {context}");
            Assert.True(
                error.Line <= lineCount + 1,
                $"line {error.Line} is beyond the document ({lineCount} lines) in {context}"
            );
            Assert.False(string.IsNullOrWhiteSpace(error.Message), context);
            Assert.DoesNotContain(Secret, error.Message);
            Assert.DoesNotContain(Secret, error.Path);
            Assert.DoesNotContain("Exception", error.Message);
            Assert.DoesNotContain("   at ", error.Message);
            Assert.True(error.Message.Length < 1500, $"message of {error.Message.Length} characters in {context}");
            if (previous is not null)
            {
                Assert.True(
                    (previous.Line, previous.Column).CompareTo((error.Line, error.Column)) <= 0,
                    $"errors not sorted in {context}"
                );
            }

            previous = error;
        }
    }

    [Theory]
    [InlineData("a: [1,\n  2\nb: {")]
    [InlineData("a: \"\\q\"")]
    [InlineData("a: 'x\nb: 2")]
    [InlineData("\0")]
    [InlineData("\ufeffversion: 1")]
    [InlineData("version: 1\u0085layers: {}")]
    [InlineData("? [a]\n: b")]
    [InlineData("? {a: b}\n: c")]
    [InlineData("- - - - - -")]
    [InlineData("%YAML 1.1\n---\nversion: 1")]
    [InlineData("%TAG ! tag:x,2000:\n---\nversion: 1")]
    [InlineData("version: 1\nlayers: !!map {}")]
    [InlineData("version: 1\nlayers: &a\n  x: *a")]
    [InlineData("&a [*a]")]
    [InlineData("version: |\n   1\n  2")]
    [InlineData("version: >-\n\n\n")]
    [InlineData("a: \"\\ud800\"")]
    [InlineData("a: \"\\U0010FFFF\"")]
    [InlineData("\"")]
    [InlineData("{")]
    [InlineData("[")]
    [InlineData(":")]
    [InlineData("-")]
    [InlineData("---\n...\n---")]
    public void Texts_that_break_a_YAML_reader_give_errors_and_no_exception(string text)
    {
        var result = ConfigurationDocument.Parse(text);

        Assert.All(result.Errors, e => Assert.True(e.Line >= 1 && e.Column >= 1));
    }

    [Fact]
    public void Deeply_nested_and_very_wide_texts_are_stopped_without_a_stack_overflow()
    {
        var deep = "version: 1\nx: " + new string('[', 100_000);
        var wide = "version: 1\nx: [" + string.Join(",", Enumerable.Repeat("1", 200_000)) + "]";
        var deepMapping =
            "version: 1\n" + string.Concat(Enumerable.Range(0, 2000).Select(i => new string(' ', i + 1) + "a:\n"));

        Assert.False(ConfigurationDocument.Parse(deep).IsValid);
        Assert.False(ConfigurationDocument.Parse(wide).IsValid);
        Assert.False(ConfigurationDocument.Parse(deepMapping).IsValid);
    }

    [Fact]
    public void Null_is_a_programming_error_not_a_bad_document()
    {
        Assert.Throws<ArgumentNullException>(() => ConfigurationDocument.Parse(null!));
    }

    [Fact]
    public void Text_cut_at_every_position_never_throws()
    {
        var text = Example.Text;
        var step = Math.Max(1, text.Length / 400);
        for (var length = 0; length <= text.Length; length += step)
        {
            var result = ConfigurationDocument.Parse(text[..length]);

            Assert.Equal(result.IsValid, result.Errors.IsEmpty);
        }
    }
}
