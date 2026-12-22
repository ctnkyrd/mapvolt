using System.Text;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The masks read only the first 16,384 characters of a very long message. What they write after a long value of the
/// connection comes from near the end of that start, so it must not be cut through anything that they hide.
/// </summary>
public sealed class ForeignErrorWindowTests
{
    private const int Read = 16 * 1024;

    // A thousand characters that the masks write as three.
    private static readonly string Long = string.Concat(Enumerable.Range(100, 250).Select(i => $"q{i}"));

    private static readonly string Start = string.Concat(Enumerable.Repeat(Long, 16));

    private static string Of(Exception error)
    {
        var output = new StringWriter();
        var secrets = new Secrets([$"Host=db.example.org;Password={Long}"]);
        using var provider = new LineLoggerProvider(secrets, output);
        provider.CreateLogger("Mapvolt.Protocols.X").LogWarning(error, "It failed.");
        var line = Assert.Single(output.ToString().Split(output.NewLine)[..^1]);
        return line[line.IndexOf(" | ", StringComparison.Ordinal)..];
    }

    // The message whose character number `Read` is the one at `inside` of `text`.
    private static string Across(string text, int inside) =>
        Start + new string('#', Read - Start.Length - inside - 1) + " " + text + " and more";

    [Theory]
    [InlineData("203.0.113.77:5432")]
    [InlineData("[2001:db8:77:0:0:9:8:7]:5432")]
    public void No_part_of_an_address_is_written_where_the_reading_ends(string address)
    {
        for (var inside = 0; inside <= address.Length + 1; inside++)
        {
            var line = Of(new IOException(Across(address, inside)));

            Assert.DoesNotContain("203", line, StringComparison.Ordinal);
            Assert.DoesNotContain("2001", line, StringComparison.Ordinal);
            Assert.EndsWith("... (cut)", line, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void No_part_of_a_value_of_the_connection_is_written_where_the_reading_ends()
    {
        for (var inside = 0; inside <= 300; inside++)
        {
            var line = Of(new IOException(Across(Long, inside)));

            Assert.DoesNotContain("q", line, StringComparison.Ordinal);
            Assert.Contains("******", line, StringComparison.Ordinal);
            Assert.EndsWith("... (cut)", line, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void No_sign_is_cut_in_two_where_the_reading_ends()
    {
        var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
        for (var inside = 0; inside <= 2; inside++)
        {
            var line = Of(new IOException(Across("\U0001F600", inside)));

            strict.GetBytes(line);
            Assert.DoesNotContain("\uFFFD", line, StringComparison.Ordinal);
        }
    }

    /// <summary>A cut inside such a text could go through an address, so nothing of it is written.</summary>
    [Fact]
    public void A_very_long_message_without_a_place_to_cut_is_only_said_to_be_cut() =>
        Assert.EndsWith(
            "IOException: ... (cut)",
            Of(new IOException(new string('7', 1_000_000))),
            StringComparison.Ordinal
        );

    [Theory]
    [InlineData(8, 8, "")]
    [InlineData(9, 8, " <- and 1 more")]
    [InlineData(12, 8, " <- and 4 more")]
    public void Of_many_errors_of_an_aggregate_8_are_written_and_the_rest_is_counted(int all, int written, string end)
    {
        var line = Of(new AggregateException(Enumerable.Range(1, all).Select(i => new IOException($"Disk {i} away."))));

        Assert.Contains($"AggregateException: {all} error(s)", line, StringComparison.Ordinal);
        Assert.Equal(written, line.Split("IOException: ").Length - 1);
        Assert.EndsWith($"Disk {written} away.{end}", line, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_message_and_an_aggregate_without_errors_are_written_as_they_are()
    {
        Assert.EndsWith("IOException: ", Of(new IOException("")), StringComparison.Ordinal);
        Assert.EndsWith(
            "AggregateException: Nothing inside.",
            Of(new AggregateException("Nothing inside.")),
            StringComparison.Ordinal
        );
    }
}
