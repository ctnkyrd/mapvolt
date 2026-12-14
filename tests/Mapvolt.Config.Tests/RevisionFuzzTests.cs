using System.Globalization;
using System.Text;

namespace Mapvolt.Config.Tests;

/// <summary>
/// Foreign input: the facts and the file <c>active</c>, which anyone with access to the
/// volume can change. 1,000 damaged files of each kind give a value and never an exception. The seed is fixed.
/// </summary>
public sealed class RevisionFuzzTests
{
    private const int Seed = 20261213;
    private const int Files = 1000;
    private const string Text = "version: 1\n# the second one\n";

    private static readonly string[] Pieces =
    [
        "{",
        "}",
        "[",
        "]",
        ":",
        ",",
        "\"",
        "\\",
        "\\ud800",
        "\\u0000",
        "\0",
        "\ufeff",
        "İ",
        "\ud83d\ude00",
        "null",
        "true",
        "-1",
        "0",
        "2",
        "1.0",
        "1e0",
        "1e999",
        "9223372036854775807",
        "9223372036854775808",
        "-9223372036854775808",
        "99999999999999999999999",
        "\"\"",
        "\"2\"",
        "{}",
        "[]",
        "{\"a\":1}",
        "\"9999-12-31T23:59:59-14:00\"",
        "\"0001-01-01T00:00:00+14:00\"",
        "\"2026-02-30T00:00:00Z\"",
        "\"2026-12-13\"",
        "// no comment",
        "\"format\": 2,",
        "\"format\": 1, \"format\": 3,",
        "\"number\": 2,",
        "\"parent\": 2,",
    ];

    [Fact]
    [Trait("Revisions", "15")]
    public void One_thousand_damaged_facts_give_a_value_and_never_an_exception()
    {
        using var folder = new RevisionFolder();
        folder.WriteRevision(1, null, RevisionFolder.Text("one"));
        folder.WriteRevision(2, 1, Text);
        folder.Write("active", "2\n");
        var good = File.ReadAllText(folder.File(RevisionFolder.Json(2)));
        var store = folder.Open();
        var random = new Random(Seed);
        var problems = new Dictionary<RevisionProblem, int>();
        var readable = 0;

        for (var number = 0; number < Files; number++)
        {
            var content = number % 10 == 0 ? Noise(random, 200) : Encoding.UTF8.GetBytes(Damage(random, good));
            folder.Write(RevisionFolder.Json(2), content);
            var context = $"file {number} (seed {Seed}):\n{Encoding.UTF8.GetString(content)}";

            var result = Value(() => store.Read(2), context);
            var list = Value(() => store.List(), context);
            Value(() => store.ReadActive(), context);

            Assert.True(result.Revision is null != result.Error is null, context);
            if (result.Revision is { } revision)
            {
                readable++;
                Assert.True(revision.Facts.Number == 2, context);
                Assert.True(revision.Text == Text, context);
                Assert.True(revision.Facts.Sha256 == RevisionFolder.Hash(Text), context);
            }
            else
            {
                var kind = result.Error!.Kind;
                Assert.True(kind is RevisionProblem.Damaged or RevisionProblem.Newer, $"{kind} for {context}");
                problems[kind] = problems.GetValueOrDefault(kind) + 1;
            }

            Assert.True(list.Length == 2 && list[1] is { Number: 1, Error: null }, context);
            Assert.True(list[0].Error is null == result.Error is null, context);
        }

        // The test is only worth something if it reaches all sides.
        Assert.True(readable > 10, $"only {readable} files stayed readable");
        Assert.True(problems.GetValueOrDefault(RevisionProblem.Damaged) > 500, "too few damaged files");
        Assert.True(problems.GetValueOrDefault(RevisionProblem.Newer) > 0, "no file of a newer format");
    }

    [Fact]
    [Trait("Revisions", "15")]
    public void One_thousand_damaged_files_active_give_a_value_and_never_an_exception()
    {
        using var folder = new RevisionFolder();
        folder.ApplyMany("one", "two");
        var store = folder.Open();
        var random = new Random(Seed);
        var numbers = 0;
        var damaged = 0;

        for (var number = 0; number < Files; number++)
        {
            var content = (number % 4) switch
            {
                0 => Noise(random, 40),
                1 => Encoding.UTF8.GetBytes(random.NextInt64().ToString(CultureInfo.InvariantCulture) + "\n"),
                _ => Encoding.UTF8.GetBytes(Damage(random, "2\n")),
            };
            folder.Write("active", content);
            var text = Encoding.UTF8.GetString(content);
            var context = $"file {number} (seed {Seed}): '{text}'";

            var active = Value(() => store.ReadActive(), context);
            Value(() => store.List(), context);

            if (active.Number is { } read)
            {
                numbers++;
                Assert.True(
                    long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var written)
                        && written == read,
                    $"{active} for {context}"
                );
            }
            else
            {
                damaged++;
                Assert.True(active.IsDamaged, $"nothing active for {context}");
            }
        }

        Assert.True(numbers > 100, $"only {numbers} files gave a number");
        Assert.True(damaged > 100, $"only {damaged} files were damaged");
    }

    /// <summary>Deep nesting ends a careless reader with a stack overflow, which no test run survives.</summary>
    [Theory]
    [InlineData("[")]
    [InlineData("{\"a\":")]
    [Trait("Revisions", "15")]
    public void Deeply_nested_facts_are_damaged(string opening)
    {
        using var folder = new RevisionFolder();
        folder.Write(RevisionFolder.Yaml(1), Text);
        folder.Write(RevisionFolder.Json(1), string.Concat(Enumerable.Repeat(opening, 60_000 / opening.Length)));

        RevisionFolder.Refused(RevisionProblem.Damaged, folder.Open().Read(1).Error);
    }

    private static T Value<T>(Func<T> action, string context)
    {
        try
        {
            return action();
        }
        catch (Exception exception)
        {
            Assert.Fail($"{exception.GetType().Name} for {context}\n{exception}");
            throw;
        }
    }

    private static byte[] Noise(Random random, int longest)
    {
        var noise = new byte[random.Next(longest)];
        random.NextBytes(noise);
        return noise;
    }

    private static string Damage(Random random, string text)
    {
        var steps = 1 + random.Next(3);
        for (var step = 0; step < steps; step++)
        {
            var at = random.Next(text.Length + 1);
            switch (random.Next(5))
            {
                case 0: // cut the end
                    text = text[..at];
                    break;
                case 1: // take a few characters out
                    text = text.Remove(at, Math.Min(random.Next(5), text.Length - at));
                    break;
                case 2: // insert a piece
                    text = text.Insert(at, Pieces[random.Next(Pieces.Length)]);
                    break;
                case 3: // another value after a colon
                {
                    var colon = text.IndexOf(": ", at, StringComparison.Ordinal);
                    var end = colon < 0 ? -1 : text.IndexOfAny([',', '}'], colon);
                    if (end >= 0)
                    {
                        text = text[..(colon + 2)] + Pieces[random.Next(Pieces.Length)] + text[end..];
                    }

                    break;
                }
                default: // one character more or less in its code
                    if (at < text.Length)
                    {
                        text = text[..at] + (char)(text[at] ^ (1 << random.Next(7))) + text[(at + 1)..];
                    }

                    break;
            }
        }

        return text;
    }
}
