using System.Text;
using System.Xml;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Names of columns as names of elements: valid, readable back, and never two columns with one name.</summary>
public sealed class XmlNameTests
{
    [Theory]
    [InlineData("parcel_id", "parcel_id")]
    [InlineData("name", "name")] // also a property of GML, but in another namespace
    [InlineData("description", "description")]
    [InlineData("identifier", "identifier")]
    [InlineData("geometry", "geometry")]
    [InlineData("İlçe", "İlçe")]
    [InlineData("a.b", "a.b")]
    [InlineData("a-1", "a-1")]
    [InlineData("_a", "_a")]
    [InlineData("2nd", "_x0032_nd")]
    [InlineData("-5", "_x002D_5")]
    [InlineData(".a", "_x002E_a")]
    [InlineData("\u0301a", "_x0301_a")] // an accent may follow a letter, not start a name
    [InlineData("a\u0301", "a\u0301")]
    [InlineData("a b", "a_x0020_b")]
    [InlineData("a:b", "a_x003A_b")]
    [InlineData("a\u0001", "a_x0001_")]
    [InlineData("a\uFFFE", "a_xFFFE_")]
    [InlineData("a/<&>\"", "a_x002F__x003C__x0026__x003E__x0022_")]
    [InlineData("a_xb", "a_x005F_xb")]
    [InlineData("_x", "_x005F_x")]
    [InlineData("a__xb", "a__x005F_xb")]
    [InlineData("a_Xb", "a_Xb")] // only the small letter begins a code
    [InlineData("a_", "a_")]
    [InlineData("a_ x", "a__x0020_x")]
    [InlineData("a_x0020_b", "a_x005F_x0020_b")] // not the name of the column "a b"
    [InlineData("\U0001F600", "_x0001F600_")]
    [InlineData("a\U0001F600b", "a_x0001F600_b")]
    public void A_name_is_escaped_and_reads_back(string name, string expected)
    {
        Assert.Equal(expected, XmlNames.Escape(name));
        Assert.Equal(expected, Written(Encoding.UTF8.GetBytes(name), isKey: false));
        Assert.Equal(expected, XmlConvert.VerifyNCName(expected));
        Assert.Equal(name, XmlConvert.DecodeName(expected));
    }

    /// <summary>In a key a dot separates the parts, and a part never stands at the start of a name.</summary>
    [Theory]
    [InlineData("1.10", "1_x002E_10")]
    [InlineData("-5", "-5")]
    [InlineData("_x", "_x005F_x")]
    [InlineData("", "")]
    public void A_part_of_a_key_has_its_own_rule(string text, string expected) =>
        Assert.Equal(expected, Written(Encoding.UTF8.GetBytes(text), isKey: true));

    [Theory]
    [InlineData(new byte[] { 0x61, 0xFF, 0x62 }, "a_xFFFD_b")]
    [InlineData(new byte[] { 0x61, 0xC4 }, "a_xFFFD_")] // the text ends inside a character
    public void Broken_UTF8_counts_as_a_replacement_character(byte[] text, string expected)
    {
        Assert.Equal(expected, Written(text, isKey: false));
        Assert.Equal(expected, Written(text, isKey: true));
    }

    /// <summary>The target gives at most 4,096 bytes at once.</summary>
    [Fact]
    public void A_long_text_is_written_in_pieces()
    {
        var plain = new string('a', 10_000);
        var dots = new string('.', 3_000);

        Assert.Equal(plain, Written(Encoding.UTF8.GetBytes(plain), isKey: true));
        Assert.Equal(dots.Replace(".", "_x002E_"), Written(Encoding.UTF8.GetBytes(dots), isKey: true));
    }

    private static string Written(byte[] text, bool isKey)
    {
        var output = new ExactTarget();
        XmlNames.Write(text, isKey, output);
        return Encoding.UTF8.GetString(output.Written);
    }

    [Fact]
    public void Random_names_are_valid_read_back_and_never_meet()
    {
        var random = new Random(20261214);
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < 5_000; i++)
        {
            names.Add(RandomText.Name(random));
        }

        var escaped = names.ToDictionary(XmlNames.Escape, name => name, StringComparer.Ordinal); // throws for equal ones

        Assert.All(escaped, pair =>
        {
            XmlConvert.VerifyNCName(pair.Key);
            Assert.Equal(pair.Value, XmlConvert.DecodeName(pair.Key));
        });
    }
}

/// <summary>Text that a database can hold and that is hard for a writer.</summary>
internal static class RandomText
{
    private static readonly string[] _pieces =
    [
        "_",
        "x",
        "_x",
        "_x0020_",
        "_x005F_",
        "0",
        "5F_",
        ".",
        "-",
        " ",
        ":",
        "a",
        "Z",
        "İ",
        "ş",
        "\u0301",
        "\u0001",
        "\t",
        "\r",
        "\n",
        "\u2028",
        "\uFFFD",
        "\uFFFE",
        "\U0001F600",
        "<",
        "&",
        "]]>",
        "\"",
        "\\",
    ];

    /// <summary>Valid text without U+0000, which PostgreSQL cannot store. Not empty.</summary>
    public static string Name(Random random)
    {
        var text = new StringBuilder();
        for (var n = random.Next(1, 7); n > 0; n--)
        {
            _ =
                random.Next(5) == 0
                    ? text.Append(Character(random))
                    : text.Append(_pieces[random.Next(_pieces.Length)]);
        }
        return text.ToString();
    }

    private static string Character(Random random)
    {
        while (true)
        {
            if (Rune.TryCreate(random.Next(1, random.Next(2) == 0 ? 0x250 : 0x110000), out var rune))
            {
                return rune.ToString();
            }
        }
    }
}
