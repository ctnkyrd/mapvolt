using System.Text.Json;

namespace Mapvolt.Host.Tests;

/// <summary>A server names 100 lines with a password at most, so the text says when there may be more.</summary>
public sealed class ApplyHeldLinesTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(99, false)]
    [InlineData(100, true)]
    public void A_full_list_of_lines_is_said_to_be_cut(int lines, bool isCut)
    {
        var held = Enumerable.Range(1, lines).Select(n => new { line = n, source = "city" });
        using var json = JsonDocument.Parse(
            JsonSerializer.Serialize(
                new
                {
                    outcome = "active",
                    revision = 43,
                    compared_with = (long?)null,
                    replaced = (long?)null,
                    content_of = 40,
                    warnings = Array.Empty<object>(),
                    layers_off = 0,
                    flush_failed = false,
                    held_passwords = held,
                }
            )
        );

        var (_, text) = ChangeText.Change(json.RootElement, true, null, 40, new ProgramName())!.Value;

        Assert.Equal(lines, text.Split(" holds the password of source ").Length - 1);
        Assert.Equal(isCut, text.EndsWith("\nOnly the first 100 lines are named.\n", StringComparison.Ordinal));
    }
}
