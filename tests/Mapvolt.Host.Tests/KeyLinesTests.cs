using System.Text;

namespace Mapvolt.Host.Tests;

/// <summary>Lines that are almost format 1, and a reader that never fails.</summary>
public sealed class KeyLinesTests
{
    private static readonly TestKey K = TestKey.Make(new Random(1216));

    private static KeyLines Parse(string text) =>
        KeyLines.Parse(Encoding.UTF8.GetBytes(KeyRig.Format + text)) ?? throw new InvalidOperationException();

    [Fact]
    public void A_file_of_garbage_lines_up_to_the_limit_is_read_without_a_fault()
    {
        var lines = KeyLines.Parse(
            Encoding.ASCII.GetBytes(KeyRig.Format + string.Concat(Enumerable.Repeat("x\n", 500_000)))
        );

        Assert.NotNull(lines);
        Assert.Equal(500_000, lines.Damaged.Length);
        Assert.Empty(lines.Good);
        Assert.Equal(2, lines.Damaged[0]);
    }

    [Fact]
    public void The_note_is_counted_in_characters_after_escapes_and_the_client_in_bytes()
    {
        var emoji = string.Concat(Enumerable.Repeat("😀", 100));
        Assert.Single(Parse(K.Line(more: $",\"note\":\"{emoji}\"")).Good);
        Assert.Single(Parse(K.Line(more: $",\"note\":\"{string.Concat(Enumerable.Repeat("\\u00e9", 100))}\"")).Good);
        Assert.Empty(Parse(K.Line(more: $",\"note\":\"{string.Concat(Enumerable.Repeat("\\u00e9", 101))}\"")).Good);
        Assert.Empty(Parse(K.Line(more: ",\"note\":\"a\\x\"")).Good); // no such escape

        Assert.Equal("planning", Parse(K.Line("pl\\u0061nning")).Good[0].Client);
        Assert.Single(Parse(K.Line(new string('c', 63))).Good);
        Assert.Empty(Parse(K.Line(new string('c', 64))).Good);
        Assert.Empty(Parse(K.Line("")).Good);
        Assert.Empty(Parse(K.Line("a\\nb")).Good); // a control character
        Assert.Empty(Parse(K.Line("\\u0001")).Good);
    }

    [Theory]
    [InlineData("}")]
    [InlineData("{")]
    [InlineData(",")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"id\":\"x\",}")]
    [InlineData("1 2")]
    public void Lines_that_are_no_object_of_format_1_are_damaged_not_fatal(string tail)
    {
        var lines = Parse(K.Line() + "\n" + tail + "\n" + K.Line() + tail + "\n");

        Assert.Single(lines.Good);
        Assert.Equal([3, 4], lines.Damaged);
    }

    [Theory]
    [InlineData("{\"format\":1}", true)]
    [InlineData(" {\t\"format\" : 1 } ", true)]
    [InlineData("{\"format\":10}", false)]
    [InlineData("{\"format\":1.0}", false)]
    [InlineData("{\"format\":1,\"x\":1}", false)]
    [InlineData("{\"format\":1}}", false)]
    [InlineData("{\"Format\":1}", false)]
    [InlineData("", false)]
    public void The_first_line_is_the_format_line_and_nothing_else(string first, bool known) =>
        Assert.Equal(known, KeyLines.Parse(Encoding.UTF8.GetBytes(first + "\n" + K.Line() + "\n")) is not null);

    [Fact]
    public void A_file_of_nothing_or_of_a_mark_of_order_has_no_format_line()
    {
        Assert.Null(KeyLines.Parse([]));
        Assert.Null(KeyLines.Parse([0xEF, 0xBB, 0xBF]));
        Assert.Null(KeyLines.Parse("\n"u8));
    }
}
