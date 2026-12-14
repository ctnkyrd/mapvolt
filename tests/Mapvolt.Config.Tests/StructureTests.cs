using System.Text;

namespace Mapvolt.Config.Tests;

/// <summary>Errors of the shape of the document: what the table of single lines cannot reach.</summary>
public sealed class StructureTests
{
    private const string OneSource =
        "version: 1\nsources:\n  c: {type: postgis, connection: env:A}\nlayers:\n  a:\n    source: c\n    table: t\n";

    public static TheoryData<string, int, int, string, string> Rows =>
        new()
        {
            { "", 1, 1, "", "The document is empty" },
            { "# only a comment\n", 1, 1, "", "The document is empty" },
            { "[1, 2]", 1, 1, "", "must be a mapping" },
            { "layers: {}", 1, 1, "version", "missing" },
            { "version: 1\nserver: 5", 2, 9, "server", "not a mapping" },
            { "version: 1\nlayers: 5", 2, 9, "layers", "not a mapping" },
            { "version: 1\nlayers:\n  a: 5", 3, 6, "layers.a", "not a mapping" },
            { "version: 1\nversion: 1", 2, 1, "", "appears twice (first on line 1)" },
            { "version: 1\nserver: &a\n  title: x", 2, 9, "", "Anchors" },
            { "version: 1\nserver: { title: x }\nwfs: *a", 3, 6, "", "Aliases" },
            { "version: !!str 1", 1, 10, "", "Tags" },
            { "version: 1\n---\nversion: 1", 2, 1, "", "more than one YAML document" },
            { "version: 1\nlayers: [", 3, 1, "", "not valid YAML" },
            { "a: [1,\n  2\nb: {", 1, 5, "", "not valid YAML near this place" },
            { "version: 1\nserver:\n\ttitle: x", 2, 1, "", "not valid YAML" },
            {
                "version: 1\nx: [[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]",
                2,
                35,
                "",
                "nested deeper than 32 levels"
            },
            { "version: 1\nserver: { title: Çarşı, titel: x }", 2, 25, "server.titel", "Did you mean \"title\"" },
            { OneSource + "    styles: {}", 8, 13, "layers.a.styles", "no style" },
            { OneSource + "    styles:\n      default: {}", 9, 16, "layers.a.styles.default.rules", "missing" },
            {
                OneSource + "    styles:\n      default:\n        rules: [{ when: { a: 1 } }]",
                10,
                17,
                "layers.a.styles.default.rules[0]",
                "draws nothing"
            },
            {
                OneSource + "    styles:\n      default:\n        rules: []",
                10,
                16,
                "layers.a.styles.default.rules",
                "needs 1 to 1,000 entries"
            },
            {
                OneSource
                    + "    styles:\n      default:\n        rules:\n          - when: 5\n            fill: \"#ffffff\"",
                11,
                19,
                "layers.a.styles.default.rules[0].when",
                "not a condition"
            },
            { "version: 1\nsources:\n  c: {type: postgis}", 3, 6, "sources.c.connection", "missing" },
            { "version: 1\nsources:\n  c: {connection: env:A}", 3, 6, "sources.c.type", "missing" },
            { "version: 1\nsources: {}\nlayers:\n  a:\n    table: t", 5, 5, "layers.a.source", "missing" },
            { OneSource.Replace("    table: t\n", ""), 6, 5, "layers.a.table", "missing" },
            { OneSource.Replace("source: c", "source: d"), 6, 13, "layers.a.source", "Did you mean \"c\"" },
        };

    [Theory]
    [MemberData(nameof(Rows))]
    public void A_wrong_shape_gives_an_error_at_its_line_and_column(
        string text,
        int line,
        int column,
        string path,
        string fragment
    )
    {
        var result = ConfigurationDocument.Parse(text);

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors, e => e.Line == line && e.Column == column);
        Assert.Equal(path, error.Path);
        Assert.Contains(fragment, error.Message);
    }

    [Fact]
    public void A_higher_version_is_refused_with_both_numbers_and_nothing_else()
    {
        var result = ConfigurationDocument.Parse("version: 2\nfuture_key: [1]\nlayers: 5");

        var error = Assert.Single(result.Errors);
        Assert.Equal((1, 10), (error.Line, error.Column));
        Assert.Contains("version 2", error.Message);
        Assert.Contains("version 1", error.Message);
    }

    [Fact]
    public void All_errors_are_listed_together_sorted_by_position()
    {
        var text = """
            version: 1
            server: { titel: x, cors: [5, "y"] }
            limits: { deadline: soon }
            sources:
              c: { type: postgis, connection: "Host=db;Password=hunter2" }
            layers:
              a: { source: d, table: "a.b.c" }
            """;

        var result = ConfigurationDocument.Parse(text);

        Assert.Equal(7, result.Errors.Length);
        Assert.Equal(result.Errors.OrderBy(e => e.Line).ThenBy(e => e.Column).ToArray(), result.Errors.ToArray());
        Assert.DoesNotContain(result.Errors, e => e.Message.Contains("hunter2"));
        Assert.Equal(
            [
                "server.titel",
                "server.cors[1]",
                "limits.deadline",
                "sources.c.connection",
                "layers.a.source",
                "layers.a.table",
            ],
            result.Errors.Select(e => e.Path).Where(p => p.Length > 0).Where(p => p != "server.cors[0]")
        );
    }

    [Fact]
    public void A_document_above_4_MB_is_refused_before_it_is_read()
    {
        var text = "version: 1\n# " + new string('x', 4 * 1024 * 1024) + "\n";

        var result = ConfigurationDocument.Parse(text);

        var error = Assert.Single(result.Errors);
        Assert.Equal((1, 1), (error.Line, error.Column));
        Assert.Contains("4,194,304", error.Message);
    }

    [Fact]
    public void A_document_just_below_4_MB_is_read()
    {
        var comment = new string('x', 4 * 1024 * 1024 - 100);

        var result = ConfigurationDocument.Parse($"version: 1\n# {comment}\n");

        Assert.True(result.IsValid);
    }

    [Fact]
    public void The_size_limit_counts_bytes_not_characters()
    {
        var text = "version: 1\n# " + new string('ş', 2 * 1024 * 1024 + 1) + "\n";

        var result = ConfigurationDocument.Parse(text);

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Nesting_up_to_the_limit_is_read()
    {
        // Root mapping is level 0; "x:" holds a list of 30 levels.
        var text = "version: 1\nx: " + new string('[', 30) + new string(']', 30);

        var result = ConfigurationDocument.Parse(text);

        var error = Assert.Single(result.Errors);
        Assert.Contains("unknown key", error.Message); // read in full, and refused for its key only
    }

    [Fact]
    public void More_than_100_errors_end_with_one_line_that_says_so()
    {
        var builder = new StringBuilder("version: 1\n");
        for (var i = 0; i < 300; i++)
        {
            builder.Append("key").Append(i).Append(": 1\n");
        }

        var result = ConfigurationDocument.Parse(builder.ToString());

        Assert.Equal(101, result.Errors.Length);
        Assert.Contains("More than 100 errors", result.Errors[^1].Message);
    }

    [Fact]
    public void Quoted_and_plain_values_keep_their_type_in_a_condition()
    {
        var result = ConfigurationDocument.Parse(
            OneSource
                + "    filter: { a: \"1\", b: 1, c: 1.5, d: true, e: \"true\", f: yes, g: null, h: [1, \"2\"], i: { gte: 1, lt: 5 } }"
        );

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        var all = Assert.IsType<Mapvolt.Core.AllOf>(result.Document.Layers[0].Filter);
        var byColumn = all.Items.GroupBy(Column).ToDictionary(g => g.Key, g => g.ToArray());
        Assert.Equal(new Mapvolt.Core.Compare("a", Mapvolt.Core.CompareOperator.Equal, "1"), byColumn["a"][0]);
        Assert.Equal(new Mapvolt.Core.Compare("b", Mapvolt.Core.CompareOperator.Equal, 1L), byColumn["b"][0]);
        Assert.Equal(new Mapvolt.Core.Compare("c", Mapvolt.Core.CompareOperator.Equal, 1.5), byColumn["c"][0]);
        Assert.Equal(new Mapvolt.Core.Compare("d", Mapvolt.Core.CompareOperator.Equal, true), byColumn["d"][0]);
        Assert.Equal(new Mapvolt.Core.Compare("e", Mapvolt.Core.CompareOperator.Equal, "true"), byColumn["e"][0]);
        Assert.Equal(new Mapvolt.Core.Compare("f", Mapvolt.Core.CompareOperator.Equal, "yes"), byColumn["f"][0]);
        Assert.Equal(new Mapvolt.Core.IsNull("g"), byColumn["g"][0]);
        var list = Assert.IsType<Mapvolt.Core.AnyOf>(byColumn["h"][0]);
        Assert.Equal(new object[] { 1L, "2" }, list.Values.ToArray());
        Assert.Equal(2, byColumn["i"].Length);
        Assert.Equal(
            [Mapvolt.Core.CompareOperator.GreaterOrEqual, Mapvolt.Core.CompareOperator.Less],
            byColumn["i"].Cast<Mapvolt.Core.Compare>().Select(c => c.Operator).Order()
        );
    }

    private static string Column(Mapvolt.Core.RowFilter filter) =>
        filter switch
        {
            Mapvolt.Core.Compare c => c.Column,
            Mapvolt.Core.AnyOf a => a.Column,
            Mapvolt.Core.IsNull n => n.Column,
            _ => throw new InvalidOperationException(),
        };

    [Theory]
    [InlineData("500ms", 500)]
    [InlineData("10s", 10_000)]
    [InlineData("5m", 300_000)]
    public void Durations_are_read_with_their_unit(string text, long milliseconds)
    {
        var result = ConfigurationDocument.Parse($"version: 1\nlimits: {{ deadline: {text} }}");

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), result.Document.Server.Limits.Deadline);
    }

    [Theory]
    [InlineData("6h", 21_600_000)]
    [InlineData("1d", 86_400_000)]
    [InlineData("366d", 31_622_400_000)]
    public void Long_durations_are_read_for_refresh(string text, long milliseconds)
    {
        var result = ConfigurationDocument.Parse(OneSource + $"    refresh: {text}");

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), result.Document.Layers[0].Refresh);
    }

    [Fact]
    public void Refresh_is_a_duration_of_at_least_a_minute()
    {
        var ok = ConfigurationDocument.Parse(OneSource + "    refresh: 6h");
        var tooShort = ConfigurationDocument.Parse(OneSource + "    refresh: 59s");

        Assert.Equal(TimeSpan.FromHours(6), ok.Document!.Layers[0].Refresh);
        Assert.Contains("from 1m to 366d", Assert.Single(tooShort.Errors).Message);
    }

    [Theory]
    [InlineData("128MB", 134_217_728L)]
    [InlineData("1GB", 1_073_741_824L)]
    [InlineData("512KB", 524_288L)]
    [InlineData("134217728", 134_217_728L)]
    [InlineData("\"2mb\"", 2_097_152L)]
    [InlineData("1024B", 1024L)]
    public void Sizes_are_read_as_bytes(string text, long bytes)
    {
        var result = ConfigurationDocument.Parse($"version: 1\nlimits: {{ waiting_bytes: {text} }}");

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        Assert.Equal(bytes, result.Document.Server.Limits.WaitingBytes);
    }

    [Fact]
    public void Limits_at_their_edges_are_read_and_beyond_them_refused()
    {
        var edge = ConfigurationDocument.Parse(
            "version: 1\nlimits: { deadline: 10m, live_rows: 100000000, waiting_bytes: 64GB, page_features: 1000000, picture_side: 4096 }"
        );
        var beyond = ConfigurationDocument.Parse(
            "version: 1\nlimits: { deadline: 601s, live_rows: 100000001, waiting_bytes: 65GB, page_features: 1000001, picture_side: 4097 }"
        );

        Assert.True(edge.IsValid, string.Join("\n", edge.Errors));
        Assert.Equal(4, beyond.Errors.Length + (beyond.Errors.Length == 5 ? -1 : 0));
        Assert.Equal(5, beyond.Errors.Length);
    }

    [Fact]
    public void Colours_with_and_without_alpha_are_read()
    {
        var result = ConfigurationDocument.Parse(
            OneSource
                + "    styles:\n      default:\n        rules:\n          - fill: \"#D0504080\"\n            stroke: { color: \"#abcdef\" }\n"
        );

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
    }

    [Fact]
    public void Turkish_letters_survive_in_titles_columns_and_values()
    {
        var text =
            OneSource.Replace(
                "    source: c\n",
                "    source: c\n    title: Çankaya Parselleri, İstanbul ığüşöç\n    abstract: |\n      Satır bir: ŞĞÜİÖÇ\n      Satır iki\n"
            ) + "    filter: { ilçe: Çankaya, \"mahalle adı\": [Ümraniye, Şişli] }\n";

        var result = ConfigurationDocument.Parse(text);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        var layer = result.Document.Layers[0];
        Assert.Equal("Çankaya Parselleri, İstanbul ığüşöç", layer.Title);
        Assert.Equal("Satır bir: ŞĞÜİÖÇ\nSatır iki\n", layer.Abstract);
        var all = Assert.IsType<Mapvolt.Core.AllOf>(layer.Filter);
        Assert.Contains(new Mapvolt.Core.Compare("ilçe", Mapvolt.Core.CompareOperator.Equal, "Çankaya"), all.Items);
        Assert.Contains(all.Items, i =>
            i is Mapvolt.Core.AnyOf { Column: "mahalle adı" } any
            && any.Values.SequenceEqual(new object[] { "Ümraniye", "Şişli" })
        );
    }

    [Theory]
    [InlineData("mapvolt_acceptance.İlçe Sınırı")]
    [InlineData("a\"; drop table x; --")]
    [InlineData("S.Capital \"Quoted\" ;")]
    public void Names_with_spaces_quotes_semicolons_capitals_and_Turkish_letters_are_accepted(string table)
    {
        var quoted = "\"" + table.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        var result = ConfigurationDocument.Parse(
            OneSource.Replace("table: t", $"table: {quoted}")
                + $"    geometry: {quoted}\n    key: [{quoted}]\n    properties: [{quoted}]\n    filter: {{ {quoted}: 1 }}\n"
        );

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        var layer = result.Document.Layers[0];
        Assert.Equal(table, layer.Table);
        Assert.Equal(table, layer.Geometry);
        Assert.Equal([table], layer.Key);
        Assert.Equal([table], layer.Properties!.Value);
        Assert.Equal(new Mapvolt.Core.Compare(table, Mapvolt.Core.CompareOperator.Equal, 1L), layer.Filter);
    }

    [Fact]
    public void Both_parts_of_a_table_name_may_be_63_bytes()
    {
        var part = new string('ç', 31) + "x";

        var result = ConfigurationDocument.Parse(OneSource.Replace("table: t", $"table: \"{part}.{part}\""));

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
    }

    [Fact]
    public void A_column_name_is_limited_to_63_bytes_not_characters()
    {
        var ok = new string('ç', 31) + "x"; // 63 bytes
        var tooLong = new string('ç', 32); // 64 bytes

        Assert.True(ConfigurationDocument.Parse(OneSource + $"    key: \"{ok}\"").IsValid);
        Assert.False(ConfigurationDocument.Parse(OneSource + $"    key: \"{tooLong}\"").IsValid);
        Assert.False(ConfigurationDocument.Parse(OneSource + $"    filter: {{ \"{tooLong}\": 1 }}").IsValid);
    }

    [Fact]
    public void Control_characters_in_text_are_refused()
    {
        var result = ConfigurationDocument.Parse("version: 1\nserver: { title: \"a\\u0001b\" }");

        var error = Assert.Single(result.Errors);
        Assert.Contains("control character", error.Message);
    }

    [Fact]
    public void A_secret_in_a_value_is_never_repeated()
    {
        foreach (var key in new[] { "connection", "public_url", "namespace" })
        {
            var text = key switch
            {
                "connection" =>
                    "version: 1\nsources:\n  c: { type: postgis, connection: \"postgres://u:SECRETMARK@h/db\" }",
                "public_url" => "version: 1\nserver: { public_url: \"https://u:SECRETMARK@h\" }",
                _ => "version: 1\nwfs: { namespace: \"u:SECRETMARK@h x\" }",
            };

            var result = ConfigurationDocument.Parse(text);

            Assert.False(result.IsValid);
            Assert.DoesNotContain(result.Errors, e =>
                e.Message.Contains("SECRETMARK") || e.Path.Contains("SECRETMARK")
            );
        }
    }

    [Fact]
    public void Environment_and_file_references_are_accepted_and_kept_as_written()
    {
        var result = ConfigurationDocument.Parse(
            "version: 1\nsources:\n  a: { type: postgis, connection: env:CITY_DB }\n  b: { type: postgis, connection: \"file:/run/secrets/db\", transfer: wkb, random_page_cost: 2 }"
        );

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        Assert.Equal(
            [
                new Mapvolt.Core.SourceDefinition("a", "env:CITY_DB", Mapvolt.Core.GeometryEncoding.Twkb, 1.1),
                new Mapvolt.Core.SourceDefinition("b", "file:/run/secrets/db", Mapvolt.Core.GeometryEncoding.Wkb, 2),
            ],
            result.Document.Sources
        );
    }

    [Fact]
    public void Overview_services_extent_and_srid_are_read()
    {
        var result = ConfigurationDocument.Parse(
            OneSource
                + "    overview: { finest: 12 }\n    services: [wfs]\n    extent: [1, 2, 3.5, 4]\n    srid: 5254\n    geometry: shape\n    key: [a, b]\n    properties: []\n"
        );

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        var layer = result.Document.Layers[0];
        Assert.Equal((Mapvolt.Core.OverviewMode.Fixed, 12), (layer.Overview, layer.FinestLevel));
        Assert.Equal(Mapvolt.Core.LayerServices.Wfs, layer.Services);
        Assert.Equal(new Mapvolt.Core.Box(1, 2, 3.5, 4), layer.Extent);
        Assert.Equal(5254, layer.Srid);
        Assert.Equal("shape", layer.Geometry);
        Assert.Equal(["a", "b"], layer.Key);
        Assert.Empty(layer.Properties!.Value);
    }
}
