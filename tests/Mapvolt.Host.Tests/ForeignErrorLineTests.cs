using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mapvolt.Core;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mapvolt.Host.Tests;

/// <summary>
/// What a line of the log holds of the message of an error that others wrote. A message of PostgreSQL that can quote a
/// value of a row is not written, every other one is short and shows its hidden signs, and no cut uncovers a part of
/// what the masks hide.
/// </summary>
public sealed class ForeignErrorLineTests
{
    internal const string NotShown =
        "(message not shown, because it can hold a value of a row; the PostgreSQL log has it)";

    private const string Value = "Zq7RowValue";
    private const int Most = 500;

    // What follows the prefix of a key.
    private const string Tail = "Qxpw7Rk2LmN9vB4cT6yH1jF8dS3aZ0eW5gU-iO_oPqE";

    private static PostgresException Postgres(string state, string message = $"refused: \"{Value}\"") =>
        new(message, "ERROR", "ERROR", state);

    private static string Line(Exception error, string? connection = null)
    {
        var output = new StringWriter();
        var secrets = connection is null ? Secrets.None : new Secrets([connection]);
        using var provider = new LineLoggerProvider(secrets, output);
        provider.CreateLogger("Mapvolt.Protocols.X").LogWarning(error, "It failed.");
        return Assert.Single(output.ToString().Split(output.NewLine)[..^1]);
    }

    private static string Of(string message, string? connection = null) => Line(new IOException(message), connection);

    [Theory]
    [InlineData("22P02")] // a text that is no number
    [InlineData("22003")] // a number out of range
    [InlineData("22008")] // a date out of range
    [InlineData("22012")]
    [InlineData("22000")]
    [InlineData("23505")]
    [InlineData("23514")]
    [InlineData("P0001")] // RAISE in a function
    [InlineData("P0004")] // ASSERT in a function
    public void An_error_that_can_quote_a_row_is_written_with_its_type_and_code_only(string state)
    {
        var line = Line(Postgres(state));

        Assert.DoesNotContain(Value, line, StringComparison.Ordinal);
        Assert.DoesNotContain("refused", line, StringComparison.Ordinal);
        Assert.Contains(nameof(PostgresException), line, StringComparison.Ordinal);
        Assert.Contains(state, line, StringComparison.Ordinal);
        Assert.Contains(NotShown, line, StringComparison.Ordinal);
    }

    /// <summary>The operator needs these messages. Some codes hold 22, 23 or P0, but not as their class.</summary>
    [Theory]
    [InlineData("42P01")]
    [InlineData("42622")]
    [InlineData("42723")]
    [InlineData("42883")]
    [InlineData("58P01")]
    [InlineData("0P000")]
    [InlineData("28P01")]
    [InlineData("57014")]
    [InlineData("XX000")]
    public void Every_other_error_of_PostgreSQL_keeps_its_message(string state)
    {
        var line = Line(Postgres(state, "relation \"t.lakes\" does not exist"));

        Assert.Contains($"{state}: relation \"t.lakes\" does not exist", line, StringComparison.Ordinal);
        Assert.DoesNotContain(NotShown, line, StringComparison.Ordinal);
    }

    private static Exception Under(int levels, Exception error)
    {
        for (var i = 0; i < levels; i++)
        {
            error = new InvalidOperationException($"level {i}", error);
        }
        return error;
    }

    // The message of an AggregateException repeats the messages of all errors in it.
    private static readonly Dictionary<string, Exception> Chains = new()
    {
        ["one level down"] = Under(1, Postgres("22P02")),
        ["under an error of ours"] = new MapvoltException(ErrorKind.Busy, "Layer a.", Postgres("22P02")),
        ["under the driver"] = new NpgsqlException("Reading failed.", Postgres("P0001")),
        ["in an aggregate"] = new AggregateException(new IOException("Disk away."), Postgres("22P02")),
        ["in an aggregate with a text"] = new AggregateException("Two failed.", Postgres("23505"), Postgres("22P02")),
        ["in an aggregate in an aggregate"] = new AggregateException(new AggregateException(Postgres("22P02"))),
        ["under an error in an aggregate"] = new AggregateException(Under(2, Postgres("22P02"))),
        ["in an aggregate under an error"] = Under(3, new AggregateException(Postgres("22P02"))),
    };

    public static TheoryData<string> Places => [.. Chains.Keys];

    [Theory]
    [MemberData(nameof(Places))]
    public void The_message_stays_out_wherever_the_error_is(string place)
    {
        var line = Line(Chains[place]);

        Assert.DoesNotContain(Value, line, StringComparison.Ordinal);
        Assert.Contains("22P02", line.Replace("P0001", "22P02", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains(NotShown, line, StringComparison.Ordinal);
        Assert.Equal(place == "in an aggregate", line.Contains("Disk away.", StringComparison.Ordinal));
    }

    /// <summary>The chain is cut at some depth. An aggregate there still has the messages below it in its own.</summary>
    [Fact]
    public void At_no_depth_of_the_chain_an_aggregate_tells_the_message()
    {
        for (var depth = 0; depth < 20; depth++)
        {
            var inner = new AggregateException(Under(1, new AggregateException(Postgres("22P02"))));
            Assert.DoesNotContain(Value, Line(Under(depth, inner)), StringComparison.Ordinal);
        }
    }

    private static int Count(string line, char sign) => line.Count(c => c == sign);

    [Fact]
    public void A_message_of_500_characters_is_whole_and_a_longer_one_is_cut_visibly()
    {
        var whole = Of(new string('#', Most));
        Assert.EndsWith(new string('#', Most), whole, StringComparison.Ordinal);

        foreach (var length in new[] { Most + 1, 1_000_000 })
        {
            var cut = Of(new string('#', length));
            Assert.InRange(Count(cut, '#'), Most - 100, Most);
            Assert.NotEqual(whole, cut); // or nobody sees that something is missing
            Assert.InRange(cut.Length, 1, whole.Length + 100);
        }
    }

    [Fact]
    public void Each_error_of_a_chain_has_its_own_500_characters()
    {
        var line = Line(
            new IOException(new string('#', 900), Postgres("42P01", new string('%', 900) + new string('$', 900)))
        );

        Assert.InRange(Count(line, '#'), Most - 100, Most);
        Assert.InRange(Count(line, '%'), Most - 100, Most);
        Assert.Equal(0, Count(line, '$'));
    }

    [Fact]
    public void A_text_of_ours_is_not_cut()
    {
        var text = "Source city: " + new string('#', 900) + " Ask the operator.";

        Assert.Contains(text, Line(new MapvoltException(ErrorKind.Busy, text)), StringComparison.Ordinal);
    }

    /// <summary>The limit counts what is written, and a sign of two UTF-16 units is written whole or not at all.</summary>
    [Fact]
    public void Shown_signs_count_as_they_are_written_and_no_sign_is_cut_in_two()
    {
        var plain = Of(new string('#', Most)).Length;
        Assert.InRange(Of(new string('\u001b', Most)).Length, 1, plain + 100);

        var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
        for (var before = Most - 20; before <= Most; before++)
        {
            strict.GetBytes(Of(new string('#', before) + "\U0001F600\U0001F600 and more than fits"));
        }
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x07)]
    [InlineData(0x08)]
    [InlineData(0x09)]
    [InlineData(0x1B)]
    [InlineData(0x7F)]
    [InlineData(0x9B)] // begins a command of a terminal, as ESC [ does
    [InlineData(0xAD)]
    [InlineData(0x200B)]
    [InlineData(0x200E)]
    [InlineData(0x2028)]
    [InlineData(0x2029)]
    [InlineData(0x202E)] // turns the direction of what follows
    [InlineData(0x2066)]
    [InlineData(0xFEFF)]
    [InlineData(0xE0041)] // a format sign of two UTF-16 units
    public void A_control_or_format_sign_is_shown_by_its_number(int code)
    {
        var sign = char.ConvertFromUtf32(code);
        foreach (var error in new Exception[] { new IOException($"<{sign}>"), Postgres("42P01", $"<{sign}>") })
        {
            var line = Line(error);

            Assert.DoesNotContain(sign, line, StringComparison.Ordinal);
            var shown = Regex.Match(line, "<([^>]+)>").Groups[1].Value;
            var units = string.Concat(sign.Select(c => $@"\\u{(int)c:X4}"));
            Assert.Matches($"(?i)^(.*{code.ToString("X4", CultureInfo.InvariantCulture)}.*|{units})$", shown);
        }
    }

    [Theory]
    [InlineData("a\nb", "a b")]
    [InlineData("a\rb", "a b")]
    [InlineData("a\r\nb", "a b")]
    [InlineData("\u015eehir \u0130zmir \u011f\u00fc\u00f6\u00e7\u0131, \u6771\u4eac, \U0001F600, C:\\new", null)]
    public void A_line_end_stays_one_space_and_ordinary_text_stays(string message, string? shown) =>
        Assert.EndsWith($"IOException: {shown ?? message}", Of(message), StringComparison.Ordinal);

    [Theory]
    [InlineData("\u0085")]
    [InlineData("\f")]
    public void A_rare_line_end_is_never_written_as_it_is(string sign) =>
        Assert.DoesNotContain(sign, Of($"a{sign}b"), StringComparison.Ordinal);

    private const string Flower = "Gx4-tulip_Vienna=91+Kb";
    private const string Connection = $"Host=db.example.org;Username=mapper;Password={Flower}";

    private static void HoldsNoPartOf(string hidden, string line)
    {
        line = line[line.IndexOf(" | ", StringComparison.Ordinal)..]; // the time before it has digits too
        for (var i = 0; i + 4 <= hidden.Length; i++)
        {
            Assert.False(line.Contains(hidden.Substring(i, 4), StringComparison.Ordinal), $"A part is in: {line}");
        }
    }

    /// <summary>Each lies across the 500th character at some step, with the cut in each of its places.</summary>
    [Theory]
    [InlineData(Flower, 0)]
    [InlineData("mvk1_" + Tail, 5)]
    [InlineData("203.0.113.77:5432", 0)]
    [InlineData("[2001:db8:77:0:0:9:8:7]:5432", 0)]
    public void The_cut_leaves_no_part_of_what_a_mask_hides(string text, int prefix)
    {
        for (var before = Most - text.Length - 5; before <= Most + 1; before++)
        {
            HoldsNoPartOf(text[prefix..], Of($"{new string('#', before)} {text} and more than fits", Connection));
        }
    }

    [Fact]
    public void A_mask_makes_a_long_message_short_before_it_is_cut()
    {
        var digits = string.Concat(Enumerable.Range(1000, 200)); // 800 of them

        Assert.EndsWith(
            "IOException: before *** after",
            Of($"before {digits} after", $"Host=db.example.org;Password={digits}"),
            StringComparison.Ordinal
        );
    }

    /// <summary>The masks look for the sign itself and for the start of a word, so they come before the signs.</summary>
    [Fact]
    public void Shown_signs_do_not_uncover_what_a_mask_hides()
    {
        Assert.EndsWith(
            "IOException: before *** after",
            Of("before tulip\t\u200bVienna after", "Host=db.example.org;Password=tulip\t\u200bVienna"),
            StringComparison.Ordinal
        );
        foreach (var hidden in new[] { "203.0.113.77", "2001:db8:77:0:0:9:8:7", Flower, Tail })
        {
            var text = hidden == Tail ? "mvk1_" + Tail : hidden;
            HoldsNoPartOf(hidden, Of($"\u001b{text}\u001b[0m", Connection));
        }
    }

    /// <summary>As before: a value of the connection is hidden in the name of the type and in the code too.</summary>
    [Theory]
    [InlineData("Npgsql", "Host=db.example.org;Username=Npgsql")]
    [InlineData("22P02", "Host=db.example.org;Password=22P02")]
    public void A_value_of_the_connection_is_hidden_in_the_whole_line(string value, string connection) =>
        Assert.DoesNotContain(
            value,
            Line(new NpgsqlException("Reading failed.", Postgres("22P02")), connection),
            StringComparison.Ordinal
        );

    /// <summary>The loop writes an error of an inspection that nobody foresaw, at the start and later.</summary>
    [Fact]
    public async Task The_lines_of_the_inspection_do_not_tell_the_message_either()
    {
        var rig = new LoopRig(_ => Task.FromException<LayerFacts>(Postgres("22P02")));
        await rig.StartAsync();
        try
        {
            await rig.RestAsync();
            var line = Assert.Single(rig.Lines, l => l.Contains("could not be compiled", StringComparison.Ordinal));

            Assert.Contains("22P02", line, StringComparison.Ordinal);
            Assert.Contains(NotShown, line, StringComparison.Ordinal);
            Assert.DoesNotContain(Value, string.Concat(rig.Lines), StringComparison.Ordinal);
        }
        finally
        {
            await rig.StopWithinASecondAsync();
        }
    }
}
