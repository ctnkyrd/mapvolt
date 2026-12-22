using System.Text.RegularExpressions;
using static Mapvolt.Config.Tests.DraftReader;

namespace Mapvolt.Config.Tests;

/// <summary>How a draft writes names: of layers, of the source, and with signs that nobody sees.</summary>
[Trait("Package", "Draft")]
public sealed class DraftNameTests
{
    /// <summary>Words that some YAML reader takes for a value without a name. In quotes they are names everywhere.</summary>
    private const string Words = "null|true|false|yes|no|on|off|y|n";

    /// <summary>The letters U+00C0 to U+017F, each group behind what stands for it. The first ones of a group are ASCII.</summary>
    private const string Letters =
        "AÀÁÂÃÄÅĀĂĄ AEÆ CÇĆĈĊČ DÐĎĐ EÈÉÊËĒĔĖĘĚ GĜĞĠĢ HĤĦ IÌÍÎÏĨĪĬĮİ IJĲ JĴ KĶ LĹĻĽĿŁ NÑŃŅŇŊ OÒÓÔÕÖØŌŎŐ OEŒ RŔŖŘ SŚŜŞŠ "
        + "TŢŤŦ ThÞ UÙÚÛÜŨŪŬŮŰŲ WŴ YÝŶŸ ZŹŻŽ aàáâãäåāăą aeæ cçćĉċč dðďđ eèéêëēĕėęě gĝğġģ hĥħ iìíîïĩīĭįı ijĳ jĵ kķĸ lĺļľŀł "
        + "nñńņňŉŋ oòóôõöøōŏő oeœ rŕŗř sśŝşšſ ssß tţťŧ thþ uùúûüũūŭůűų wŵ yýÿŷ zźżž";

    [Theory]
    [InlineData("osm.2024 roads|2024.roads|osm.10×20|osm.a÷b", "osm_2024_roads|_2024_roads|osm_10_20|osm_a_b")]
    [InlineData("a.roads!|a.(old) roads|a. a |!a!.b", "a_roads|a_old_roads|a_a|a_b")] // signs at an end are dropped
    [InlineData("a.my-roads|a.a__b|a.a--b|a.a - b|a._b_", "a_my-roads|a_a__b|a_a--b|a_a_b|a__b_")]
    [InlineData("public.-roads|public.--x-|-a-.-b-", "roads|x|a_b")]
    [InlineData("a.-|a._|a.!|public.道路!", "a_layer|a_layer_2|a_layer_3|layer")]
    [InlineData("public.yol٣|public.ａb|public.x²y", "yol|b|x_y")] // a digit or letter only for Unicode, not for a name
    [InlineData("public.a\u0903b|public.c\u20ddd|public.10×20", "ab|cd|_10_20")] // a spacing and an enclosing mark
    [InlineData("public.layer|public.!|public.layer_2|public.?", "layer|layer_2|layer_2_2|layer_3")]
    public void Signs_and_digits_in_a_layer_name(string tables, string expected)
    {
        DraftLayer[] layers = [.. tables.Split('|').Select(t => t.Split('.')).Select(t => Layer(t[0], t[1]))];

        Assert.Equal(expected.Split('|'), Names(layers));
    }

    [Fact]
    public void Every_latin_letter_with_a_mark_becomes_ASCII()
    {
        var layers = new List<DraftLayer>();
        var expected = new List<string>();
        foreach (var group in Letters.Split(' '))
        {
            var ascii = group.TrimEnd([.. group.Where(c => c > '\u007f')]);
            foreach (var letter in group[ascii.Length..])
            {
                expected.Add($"x{ascii}x{layers.Count}");
                layers.Add(Layer("public", $"x{letter}x{layers.Count}"));
            }
        }

        Assert.Equal(190, layers.Count);
        Assert.Equal(expected, Names([.. layers]));
    }

    [Fact]
    public void A_word_that_YAML_reads_as_a_value_stands_in_quotes()
    {
        foreach (
            var word in Words
                .Split('|')
                .SelectMany(w => new[] { w, w.ToUpperInvariant(), char.ToUpperInvariant(w[0]) + w[1..] })
        )
        {
            DraftLayer[] layers = [new("public", word, word, null, null, []), Layer(word, "a")];

            var text = Draft.Write("env:" + word, [], [.. layers], []);

            var document = Read(text, layers, word, "env:" + word);
            Assert.Equal([word, word + "_a"], document.Layers.Select(l => l.Name));
            Assert.Equal(word.ToLowerInvariant(), document.Sources[0].Name);
            var plain = Regex.Replace(text!, "\"[^\"]*\"", "");
            Assert.DoesNotMatch($@"(?i)(?<![\w-])({Words})(?![\w-])", plain);
        }
    }

    [Theory]
    [InlineData("env:CITY_DB", "city_db")]
    [InlineData("env:_Db1", "_db1")]
    [InlineData("file:/run/secrets/db", "database")]
    [InlineData("file:/a \"b\" \\n #c: \u2028\u202e/İl", "database")]
    public void A_source_is_named_after_its_variable(string connection, string expected)
    {
        Assert.True(Draft.IsReference(connection));
        var document = Read(Draft.Write(connection, [], [], []), [], connection: connection);
        Assert.Equal(expected, document.Sources[0].Name);
    }

    [Fact]
    public void Anything_else_is_not_a_reference_and_is_never_repeated()
    {
        const string Wrong =
            "|CITY_DB|env:|env:1A|env:A-B|env:A B|env:A\n|env:İL|ENV:A| env:A|file:|file:/|file:a|file:/a\nb|FILE:/a|"
            + "Host=h;Password=p|postgres://u:p@h/db|env:A;Password=p";
        string[] wrong = [.. Wrong.Split('|'), "env:" + AccessKey, "env:x" + AccessKey, "file:/" + AccessKey];

        Assert.All(wrong, t => Assert.False(Draft.IsReference(t), Show(t)));
        var failure = Assert.ThrowsAny<Exception>(() => Draft.Write("Host=h;Password=hunter2", [], [], []));
        Assert.DoesNotContain("hunter2", failure.ToString(), StringComparison.Ordinal);
    }

    /// <summary>The variable gives the source its name, and a YAML reader takes a key of at most 1,024 characters.</summary>
    [Fact]
    public void A_variable_has_at_most_1024_characters_in_a_draft_but_not_in_a_document()
    {
        var most = "env:" + new string('A', 1024);
        var file = "file:/" + new string('a', 5000); // gives no name, so it has no limit
        foreach (var connection in new[] { most, file })
        {
            Assert.True(Draft.IsReference(connection));
            Read(Draft.Write(connection, [], [Layer("a", "b")], []), [Layer("a", "b")], connection: connection);
        }

        Assert.False(Draft.IsReference(most + "A"));
        var text = $"version: 1\nsources: {{a: {{type: postgis, connection: {most}A}}}}";
        Assert.Equal(most + "A", Assert.Single(ConfigurationDocument.Parse(text).Document!.Sources).Connection);
    }

    [Theory]
    [InlineData("a\u200bb", "a\\u200Bb")]
    [InlineData("\U000e0001a", "\\U000E0001a")]
    [InlineData("a\nb\u001b[2J", "a\\u000Ab\\u001B[2J")]
    [InlineData("a\u00a0b\u3164", "a\\u00A0b\\u3164")]
    [InlineData("\U0001d159a\U00016fe4\U00013441\U00013442", "\\U0001D159a\\U00016FE4\\U00013441\\U00013442")] // drawn as nothing
    [InlineData("İlçe Sınırı \\ \"x\" # a\u0301 道路 \ud83d\ude00", "İlçe Sınırı \\ \"x\" # a\u0301 道路 \ud83d\ude00")]
    [InlineData("", "")]
    public void A_hidden_sign_is_shown_as_its_number(string text, string expected)
    {
        Assert.Equal(expected, Draft.Visible(text));
    }

    [Fact]
    public void Exactly_the_hidden_signs_of_Unicode_are_shown()
    {
        for (var code = 0; code <= 0x10ffff; code++)
        {
            var sign = code is >= 0xd800 and <= 0xdfff ? ((char)code).ToString() : char.ConvertFromUtf32(code);
            var number = code > 0xffff ? $"\\U{code:X8}" : $"\\u{code:X4}";
            var (seen, expected) = (Draft.Visible(sign), IsHidden(code) ? number : sign);
            Assert.True(seen == expected, $"U+{code:X4} is shown as {Show(seen)}");
        }
    }

    [Fact]
    public void A_visible_text_and_a_comment_hide_a_key()
    {
        string[] texts =
        [
            AccessKey,
            $"\u200b{AccessKey}\n",
            $"\"{AccessKey.ToUpperInvariant()}\"",
            "a\u200bb\r\nc\ud800",
        ];

        var lines = Draft.Write(Connection, [.. texts], [], [])!.Split('\n');

        foreach (var text in texts)
        {
            var visible = Draft.Visible(text);
            Assert.DoesNotContain(Body, visible, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("# " + visible, lines); // one rule for the file and for the terminal
        }
    }
}
