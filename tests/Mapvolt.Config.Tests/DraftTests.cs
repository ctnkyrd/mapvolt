using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Mapvolt.Core;
using static Mapvolt.Config.Tests.DraftReader;

namespace Mapvolt.Config.Tests;

/// <summary>
/// The draft of a configuration document. Names come from a database where others may create tables, so no name and no
/// comment may change what the document says. The words of the comments belong to the caller and are not checked here.
/// </summary>
[Trait("Package", "Draft")]
public sealed class DraftTests
{
    /// <summary>Every sign that some reader takes for the end of a line.</summary>
    private const string LineEnds = "\n\r\u0085\u2028\u2029\u000b\u000c";

    [Fact]
    public void A_draft_parses_to_the_layers_it_was_made_from()
    {
        DraftLayer[] layers =
        [
            new("public", "roads", "geom", null, GeometryKind.Line, []),
            new("osm", "İlçe Sınırı", "şekil", 3857, GeometryKind.Polygon, ["The rows say 3857."]),
            new("Osm", "points", "the geom", 4326, GeometryKind.Point, ["One", "Two"]),
            new("osm", "mixed", "geom", null, null, []),
        ];

        var text = Write(layers);

        var document = Read(text, layers);
        Assert.Equal("city_db", Assert.Single(document.Sources).Name);
        Assert.Contains("İlçe Sınırı", text, StringComparison.Ordinal); // stays readable
        Assert.Equal(text, Write(layers)); // the same bytes each time
    }

    /// <summary>
    /// A whole draft, so that nobody changes its form unseen. Both names have the same place in the list of colours, so
    /// the second one has the next colour.
    /// </summary>
    [Fact]
    public void A_draft_looks_like_this()
    {
        DraftLayer[] layers =
        [
            new("public", "landuse", "geom", 3857, GeometryKind.Polygon, ["First note.", "Second note."]),
            new("public", "buildings", "the geom", null, null, []),
        ];
        DraftSection[] leftOut = [new(["Reason one:", "what to do."], ["osm.a", "osm.b"]), new(["Reason two:"], ["c"])];
        const string Expected = """
            # A header
            # of two lines.

            version: 1

            sources:
              city_db: { type: postgis, connection: "env:CITY_DB" }

            layers:
              landuse:
                # First note.
                # Second note.
                title: landuse
                source: city_db
                table: "public.landuse"
                geometry: geom
                srid: 3857
                styles:
                  default:
                    rules:
                      - fill: "#eecadc"
                        stroke: { color: "#d06a9c", width: 1 }
              buildings:
                title: buildings
                source: city_db
                table: "public.buildings"
                geometry: "the geom"
                styles:
                  default:
                    rules:
                      - fill: "#cbd0d7"
                        stroke: { color: "#6b7a8f", width: 1.5 }
                        symbol: { shape: circle, size: 6, fill: "#6b7a8f" }

            # Reason one:
            # what to do.
            #   osm.a
            #   osm.b

            # Reason two:
            #   c

            """;

        var text = Draft.Write(Connection, ["A header", "of two lines."], [.. layers], [.. leftOut]);

        Assert.Equal(Expected, text);
    }

    [Theory]
    [InlineData("null|~|true|no|0|-1|1e3|.nan|0x10|2026-12-22|<<|=")]
    [InlineData("&a|*a|!x|!!str a|- a|? a|%YAML 1.1|@a|`a`|{a: b}|[a]|---|...|>|#d05040")]
    [InlineData("a: b|a #b|#|:|a:|'|''|a\"b|a\\|\\|\\\"|\\n|\\u0041|a\\\" #| a | ")]
    [InlineData("$(id)|%s|{0}|a;b|a,b|a/b|../a|<b>|&amp;|--|a'); DROP TABLE x; --")]
    [InlineData("a\u2028b|a\u2029b|\ufeff|a\ufeff|\u202eab|\u2066a\u2069|a\u200bb|a\u00adb|\ue000|\u0378|\uffff")]
    [InlineData("\U000e0001a|\U0010ffff|\ud83d\ude00|a\u00a0b|\u3000|\u3164|a\ufe0f|a\u0301|\u212a|道路|дороги|طرق")]
    public void A_name_is_only_a_name_whatever_it_spells(string names)
    {
        foreach (var name in names.Split('|').Where(n => !n.Contains('.')))
        {
            DraftLayer[] layers = [new(name, "a", "g", null, null, []), new("s", name, name, 4326, null, [name])];

            Assert.All(layers, l => Assert.True(Draft.CanHold(l.Schema, l.Table, l.Geometry), Show(name)));
            Read(Write(layers), layers, Show(name));
        }
    }

    [Fact]
    public void A_name_that_a_document_cannot_hold_is_refused_and_never_written()
    {
        var most = new string('ş', 31) + "a"; // 63 bytes, the longest name of PostgreSQL
        Assert.True(Draft.CanHold(most, most, most));
        Read(Write(Layer(most, most)), [Layer(most, most)]);

        string[] bad =
        [
            .. "|a\nb|a\r|\ta|\0|\u001b[2J|\u007f|a\u0085b".Split('|'),
            most + "a",
            AccessKey,
            "x" + AccessKey,
            "\uDBFF\uDAF7\uDD82", // half a surrogate pair before a whole one
            "\uD800\uD9F7\uDE26",
        ];
        foreach (var name in bad)
        {
            Assert.False(Draft.CanHold(name, "a", "g"), Show(name));
            Assert.False(Draft.CanHold("s", name, "g"), Show(name));
            Assert.False(Draft.CanHold("s", "a", name), Show(name));
            Assert.ThrowsAny<Exception>(() => Write(Layer("s", name)));
        }

        Assert.False(Draft.CanHold("a.b", "c", "g"));
        Assert.False(Draft.CanHold("a", "b.c", "g"));
        Assert.ThrowsAny<Exception>(() => Write(Layer("a", "b.c")));
        // The source reads the table as SQL does: "b" with its quotes would be the table b. A column is a plain name.
        Assert.False(Draft.CanHold("\"a\"", "b", "g"));
        Assert.False(Draft.CanHold("a", "\"b\"", "g"));
        Assert.ThrowsAny<Exception>(() => Write(Layer("a", "\"b\"")));
        DraftLayer column = new("a", "b", "\"g.h\"", null, null, []);
        Assert.True(Draft.CanHold(column.Schema, column.Table, column.Geometry));
        Read(Write(column), [column]);
    }

    [Fact]
    public void Every_line_of_a_comment_starts_with_a_hash()
    {
        string[] attacks =
        [
            .. LineEnds.Select(c => $"{c}  evil: {{ source: city_db, table: a.b }}{c}"),
            "\r\nlayers:\r\n",
            "\n---\n\n...\n%YAML 1.1\n---",
            "\"\n    filter: { a: 1 }\n",
            "'\n\n\nserver: { title: x }\nclients: { x: {} }\n",
            "\ufeff\u202e#\u2066\ud800\n\ud83d\ude00\\\n",
        ];
        var number = 0;
        string Next(string attack) => $"FROM{++number}.{attack}.TO{number}.";
        ImmutableArray<string> All() => [.. attacks.Select(Next)];
        var header = All();
        DraftLayer[] layers = [Layer("s", "a") with { Notes = All() }, Layer("s", "b") with { Notes = All() }];
        var plain = Write(Layer("s", "a"), Layer("s", "b"));

        var text = Draft.Write(Connection, header, [.. layers], [new(All(), All()), new(All(), All())]);

        var document = Read(text, layers);
        Assert.Equal(ConfigurationDocument.Parse(plain!).Document!.Digest, document.Digest);
        var lines = text!.Split(LineEnds.ToCharArray());
        for (var i = 1; i <= number; i++)
        {
            var line = Assert.Single(lines, l => l.Contains($"FROM{i}.", StringComparison.Ordinal));
            // only the notes of a layer may stand further in
            var isNote = i > attacks.Length && i <= 3 * attacks.Length;
            Assert.StartsWith("#", isNote ? line.TrimStart(' ') : line, StringComparison.Ordinal);
            Assert.EndsWith($".TO{i}.", line, StringComparison.Ordinal);
        }

        Assert.True(Array.FindIndex(lines, l => l.Contains("FROM1.")) < Array.IndexOf(lines, "version: 1"));
    }

    [Fact]
    public void Nothing_of_the_form_of_a_key_reaches_the_text()
    {
        var upper = AccessKey.ToUpperInvariant();
        var split = AccessKey.Insert(20, "\u200b");
        ImmutableArray<string> comments = [AccessKey, $"a {upper}b", $"MvK1_{Body}{Body}", split];
        DraftLayer[] layers =
        [
            Layer("mvk1", Body, [.. comments]), // the two parts make the form only as the name of the layer
            Layer("MVK1", Body),
            Layer("public", "mvk1 " + Body), // after the space is replaced
            Layer("public", AccessKey.Insert(20, "\u0301")), // after the accent is dropped
            Layer("mvk1", Body[..41]),
            Layer("public", "mvk1_" + Body[..41]), // the same name again: _2 makes the 43 characters full
            Layer("public", "mvk1 " + Body[..41]),
        ];
        Assert.All(layers, l => Assert.True(Draft.CanHold(l.Schema, l.Table, l.Geometry), l.Table));

        var text = Draft.Write(Connection, comments, [.. layers], [new(comments, comments)]);

        var document = Read(text, layers); // checks the text for the form of a key
        string[] names = ["layer", "layer_2", "layer_3", "layer_4", "mvk1_" + Body[..41], "layer_5", "layer_6"];
        Assert.Equal(names, document.Layers.Select(l => l.Name));
        var written = text!.Split('\n').Where(l => l.TrimStart(' ').StartsWith('#'));
        Assert.All(written, l => Assert.DoesNotContain(Body, l, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("public.roads|osm.roads|Public.Roads", "roads|osm_roads|Public_Roads")]
    [InlineData("public.yapı|public.İlçe Sınırı|public.ğüşıöçĞÜŞİÖÇ", "yapi|Ilce_Siniri|gusiocGUSIOC")]
    [InlineData("public.s\u0327ehir I\u0307l|public.Straße", "sehir_Il|Strasse")] // first: written with combining marks
    [InlineData("public.2024 roads|public.a - / : b", "_2024_roads|a_b")]
    [InlineData("public.дороги|дороги.roads|osm.道路", "layer|layer_roads|osm_layer")]
    // A name that is taken gets the next free number, in the order of the document.
    [InlineData("a_b.c|a.b_c", "a_b_c|a_b_c_2")]
    [InlineData("public.a b|public.a_b|public.a+b", "a_b|a_b_2|a_b_3")]
    [InlineData("public.a_b_2|public.a b|public.a_b", "a_b_2|a_b|a_b_3")] // the number itself can be taken
    public void Layers_are_named_after_their_tables(string tables, string expected)
    {
        DraftLayer[] layers = [.. tables.Split('|').Select(t => t.Split('.')).Select(t => Layer(t[0], t[1]))];

        Assert.Equal(expected.Split('|'), Names(layers));
    }

    /// <summary>The largest survey, with names that all become the same one. Every layer needs a name of its own.</summary>
    [Fact]
    public void Five_thousand_tables_without_a_latin_letter_all_get_a_name()
    {
        DraftLayer[] layers =
        [
            .. Enumerable.Range(0, 5000).Select(i => Layer("public", $"{(char)('а' + i % 32)}{(char)(0x4e00 + i)}")),
        ];

        Assert.Equal(5000, Names(layers).Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(GeometryKind.Empty)]
    [InlineData(GeometryKind.Point)]
    [InlineData(GeometryKind.Line)]
    [InlineData(GeometryKind.Polygon)]
    public async Task A_drafted_style_draws_the_same_as_no_style(GeometryKind? kind)
    {
        for (var i = 0; i < 40; i++) // names enough for every colour
        {
            var layer = Layer("public", $"t{i}") with { Kind = kind };
            var none =
                $"version: 1\nsources: {{s: {{type: postgis, connection: env:A}}}}\nlayers: {{t{i}: {{source: s, table: a}}}}";

            Assert.Equal(await Rule(none, kind), await Rule(Write(layer)!, kind));
        }
    }

    private static async Task<string> Rule(string text, GeometryKind? kind)
    {
        var parsed = ConfigurationDocument.Parse(text);
        Assert.True(parsed.IsValid, string.Join("\n", parsed.Errors));
        var sources = new FakeSources(new FakeSource { Kind = kind });
        var ct = TestContext.Current.CancellationToken;
        var result = await SnapshotCompiler.CompileAsync(parsed.Document, 1, sources, new FakeProjection(), ct);
        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        var style = Assert.Single(Assert.Single(result.Snapshot.Layers.Values).Styles);
        var rule = Assert.Single(style.Rules);
        var dashes = (rule.Line?.Dash.Length ?? 0) + (rule.Symbol?.Outline?.Dash.Length ?? 0);
        return $"{style.Name} {style.Opacity} {dashes} {rule}";
    }

    [Fact]
    public void One_more_table_adds_one_block_and_changes_few_colours()
    {
        DraftLayer[] layers = [.. Enumerable.Range(0, 60).Select(i => Layer("osm", $"table{i}", $"Note {i}"))];
        var before = Write(layers)!.Split('\n');
        var recoloured = 0;
        for (var at = 0; at <= layers.Length; at++)
        {
            var after = Write([.. layers[..at], Layer("osm", "new", "A new one"), .. layers[at..]])!.Split('\n');

            var start = Array.FindIndex(after, l => l.Contains("A new one"));
            start = Math.Min(start, Array.FindIndex(after, l => l.Contains("osm_new")));
            var added = after.Length - before.Length;
            string[] rest = [.. after[..start], .. after[(start + added)..]];
            Assert.Equal(before[..start], rest[..start]); // also the colours
            Assert.Equal(before.Select(WithoutColour), rest.Select(WithoutColour));
            recoloured += before.Zip(rest).Count(p => p.First != p.Second);
        }

        Assert.True(recoloured <= 3 * 61, $"One more table changes {recoloured / 61.0:N1} colours on average.");
    }

    private static string WithoutColour(string line) => Regex.Replace(line, "#[0-9a-fA-F]{6}", "#");

    [Fact]
    public void A_layer_never_has_the_colour_of_the_three_before_it()
    {
        DraftLayer[] layers = [.. Enumerable.Range(0, 300).Select(i => Layer("osm", $"table{i}"))];

        var colours = Read(Write(layers), layers).Model.Layers.Select(l => l.Styles[0].Rules[0].Line!.Color).ToArray();

        Assert.Equal(12, colours.Distinct().Count());
        for (var i = 0; i < colours.Length; i++)
        {
            Assert.DoesNotContain(colours[i], colours[Math.Max(0, i - 3)..i]);
        }
    }

    [Fact]
    public void A_draft_without_layers_parses_and_takes_a_layer_that_is_typed_below()
    {
        var text = Draft.Write(Connection, ["None"], [], [new(["Heading"], ["public.a", "public.b"])]);

        Read(text, []);
        Assert.Contains("\nlayers:\n", text, StringComparison.Ordinal);
        var typed = text!.Replace("\nlayers:\n", "\nlayers:\n  a: { source: city_db, table: public.a }\n");
        Assert.Equal("public.a", Assert.Single(ConfigurationDocument.Parse(typed).Document!.Layers).Table);
        Read(Draft.Write(Connection, [], [], []), []);
    }

    [Fact]
    public void A_draft_above_the_size_that_the_reader_takes_is_null()
    {
        const int Limit = 4 * 1024 * 1024;
        string? Filled(int length, char sign = 'x') =>
            Draft.Write(Connection, [new string(sign, length)], [Layer("a", "b")], []);
        var frame = Filled(1000)!.Length - 1000;

        var largest = Filled(Limit - frame);

        Assert.Equal(Limit, Encoding.UTF8.GetByteCount(largest!));
        Read(largest, [Layer("a", "b")]);
        Assert.Null(Filled(Limit - frame + 1));
        Assert.Null(Filled(Limit / 2, 'ş')); // two bytes each: the limit counts bytes, not characters
    }
}
