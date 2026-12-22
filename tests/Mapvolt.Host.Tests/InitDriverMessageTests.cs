using System.Text.RegularExpressions;
using Mapvolt.Sources.PostGis;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mapvolt.Host.Tests;

/// <summary>
/// What <c>init</c> shows of a message that the driver or the database wrote: the same as the log of the server. Whoever
/// answers at the port chooses the text, and some errors quote a value.
/// </summary>
[Trait("Package", "Draft")]
public sealed class InitDriverMessageTests : IDisposable
{
    private const string Says = "The driver says: ";
    private const string Value = "Zq7RowValue";
    private const int Most = 500;

    private readonly InitRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static PostgresException Postgres(string state, string message) => new(message, "FATAL", "FATAL", state);

    private async Task<string> SaidAsync(Exception error)
    {
        var run = await _rig.RunAsync(_ => throw new SurveyException(SurveyStop.ConnectionFailed, inner: error));
        Assert.Equal((1, 0, 2), (run.Code, run.Draft.Length, run.Lines.Length));
        Assert.StartsWith(Says, run.Lines[1], StringComparison.Ordinal);
        return run.Lines[1][Says.Length..];
    }

    /// <summary>What the log of the server has of this error, after its type.</summary>
    private static string Logged(Exception error)
    {
        using var log = new LineLoggerProvider(new Secrets([InitRig.Usual]), TextWriter.Null);
        var line = log.Format(DateTimeOffset.UnixEpoch, LogLevel.Warning, "Mapvolt.X", "It failed.", error);
        var start = $" | {error.GetType().Name}: ";
        return OneMask(line[(line.IndexOf(start, StringComparison.Ordinal) + start.Length)..]);
    }

    /// <summary>A key that is masked twice has other stars, also where the text is cut.</summary>
    private static string OneMask(string text) => Regex.Replace(text, @"mvk1_\**", "mvk1_***");

    /// <summary>
    /// Also while connecting: since PostgreSQL 17 a trigger on the event login runs a function for each new session. It
    /// can read any table, and its error arrives before the first statement of init.
    /// </summary>
    [Theory]
    [InlineData("22P02")]
    [InlineData("22003")]
    [InlineData("23505")]
    [InlineData("P0001")] // RAISE in a function
    public async Task A_message_that_can_hold_a_value_is_not_shown(string state)
    {
        var said = await SaidAsync(Postgres(state, $"refused: \"{Value}\""));

        Assert.Equal($"{state} {ForeignErrorLineTests.NotShown}", said);
    }

    /// <summary>
    /// Nearly always a wrong value in the connection, but a function at the login can raise it too. So the message stays
    /// out, and the text says where to look first.
    /// </summary>
    [Theory]
    [InlineData(SurveyStop.ConnectionFailed)]
    [InlineData(SurveyStop.ConnectionLost)]
    public async Task A_refused_setting_names_the_likely_cause_without_the_message(SurveyStop reason)
    {
        var error = Postgres("22023", $"invalid value for parameter \"TimeZone\": \"{Value}\"");

        var run = await _rig.RunAsync(_ => throw new SurveyException(reason, inner: error));

        Assert.Equal((1, 0, 2), (run.Code, run.Draft.Length, run.Lines.Length));
        Assert.Equal(
            "PostgreSQL reported error 22023. Often a setting of the connection is wrong: check Options and Timezone in "
                + $"{_rig.Reference}. The PostgreSQL log has the message.",
            run.Lines[1]
        );
    }

    [Theory]
    [InlineData("08P01")]
    [InlineData("0P000")]
    [InlineData("42P01")]
    public async Task Every_other_message_of_the_database_is_shown(string state) =>
        Assert.Equal($"{state}: no \"{Value}\"", await SaidAsync(Postgres(state, $"no \"{Value}\"")));

    [Fact]
    public async Task A_message_of_500_characters_is_whole_and_a_longer_one_is_cut_visibly()
    {
        var whole = new string('#', Most);
        Assert.Equal(whole, await SaidAsync(new NpgsqlException(whole)));

        foreach (var length in new[] { Most + 1, 1_000_000 })
        {
            var said = await SaidAsync(new NpgsqlException(new string('#', length)));
            Assert.InRange(said.Count(c => c == '#'), Most - 100, Most);
            Assert.NotEqual(whole, said); // or nobody sees that something is missing
            Assert.InRange(said.Length, 1, Most + 100);
        }
    }

    /// <summary>One rule in one place: a later change of the log is a change of init as well.</summary>
    [Fact]
    public async Task Init_shows_what_the_log_shows()
    {
        const string City = "hidden_city";
        List<string> texts =
        [
            "a\r\nb\nc\u2028d\u0085e\u001b[2J\u202e",
            new string('\u001b', Most),
            string.Concat(Enumerable.Repeat("\U0001F600", Most)),
            string.Concat(Enumerable.Repeat("İlçe ğ ", 100)),
            string.Concat(Enumerable.Repeat(City, 5000)), // the mask makes it shorter
            $"mvk1_{new string('k', 2000)} 10.20.30.40:5433 [fe80::1]:5432 127.0.0.1",
        ];
        // A value, an address and a key across each place where something could be cut.
        foreach (var hidden in new[] { City, "10.20.30.40", $"mvk1_{new string('k', 43)}" })
        {
            texts.AddRange(new[] { 495, 16 * 1024 - 5 }.Select(at => new string('#', at) + hidden + " end"));
        }

        foreach (var text in texts)
        {
            foreach (var error in new Exception[] { new NpgsqlException(text), Postgres("28000", text) })
            {
                var said = await SaidAsync(error);

                Assert.Equal(Logged(error), OneMask(said));
                Assert.DoesNotContain("hidden", said, StringComparison.Ordinal);
                Assert.DoesNotContain("10.2", said, StringComparison.Ordinal);
                Assert.DoesNotContain("kkkk", said, StringComparison.Ordinal);
            }
        }
    }
}
