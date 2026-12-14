using System.Globalization;
using static Mapvolt.Config.Tests.ComparisonDocs;

namespace Mapvolt.Config.Tests;

/// <summary>The difference of two documents as text for an operator.</summary>
[Trait("Package", "Comparison")]
public sealed class ComparisonTextTests
{
    private const string NoChange = "No change. The documents say the same; only comments or layout may differ.";

    private static Statement Only(string before, string after) => Assert.Single(Statements(Describe(before, after)));

    private static string Style(string content) => $"table: t, styles: {{ default: {{ {content} }} }}";

    // ---- whole texts, word for word ----

    private static (string Before, string After) WholeExample()
    {
        const string disputed = "{ when: { status: disputed }, fill: \"#d05040\" }";
        const string one = "{ stroke: { color: \"#111111\" } }";
        const string two = "{ stroke: { color: \"#222222\" } }";
        var others = string.Concat(
            Enumerable.Range(1, 12).Select(i => $"  other_{i}: {{ source: city, table: public.o{i} }}\n")
        );
        var before =
            $$"""
                version: 1
                limits: { deadline: 10s, waiting_bytes: 128MB }
                sources:
                  city: { type: postgis, connection: "env:CITY_DB" }
                layers:
                  roads:
                    source: city
                    table: osm.roads
                    filter: { tunnel: false }
                    styles: { default: { rules: [{{one}}, {{two}}] } }
                  parcels:
                    title: Cadastral parcels of the municipalities of the Ankara region, status 2025
                    source: city
                    table: cadastre.parcels
                    styles:
                      default: { rules: [{ fill: "#b08060", stroke: { color: "#604020", width: 1 } }] }
                      outline: { rules: [{{one}}] }
                  server: { source: city, table: public.server_a }
                  stops: { source: city, table: transit.stops }

                """ + others;
        var after =
            $$"""
                version: 1
                limits: { deadline: 20s, waiting_bytes: 256MB }
                sources:
                  city: { type: postgis, connection: "env:CITY_DB_2" }
                  arch: { type: postgis, connection: "env:ARCH_DB" }
                layers:
                  parcels:
                    title: Cadastral parcels of the municipalities of the Ankara region, status 2026
                    source: city
                    table: cadastre.parcels
                    styles:
                      default:
                        rules: [{{disputed}}, { fill: "#a07050", stroke: { color: "#604020", width: 1.5 } }]
                      night: { rules: [{{one}}, {{two}}] }
                  roads:
                    source: city
                    table: osm.roads
                    styles: { default: { rules: [{{two}}, {{one}}] } }
                  server: { title: "Alarm\u202Egnp", source: city, table: public.server_b }
                  lakes: { source: city, table: public.lakes }

                """ + others;
        return (before, after);
    }

    [Fact]
    public void The_whole_example_word_for_word()
    {
        var (before, after) = WholeExample();

        const string expected = """
              ~ server        limits.deadline 10s -> 20s
              ~ server        limits.waiting_bytes 128MB -> 256MB
              ~ source city   connection env:CITY_DB -> env:CITY_DB_2 (read by 16 layers)
              + source arch   added: postgis, connection env:ARCH_DB
              ~ layers        order changed. Capabilities list the layers in the new order.
              ~ parcels       title "...a region, status 2025" -> "...a region, status 2026"
              ~ parcels       style "default", rule 1 added: when.status disputed, fill #d05040
              ~ parcels       style "default", rule 2 (was 1): fill #b08060 -> #a07050
              ~ parcels       style "default", rule 2 (was 1): stroke.width 1 -> 1.5
              ~ parcels       style "night" added: 2 rules
              ~ parcels       style "outline" removed
              ~ roads         filter.tunnel false -> (not set)
              ~ roads         style "default", rules: order changed
              ~ layer server  title (not set) -> "Alarm\u202Egnp"
              ~ layer server  table public.server_a -> public.server_b
              + lakes         added: table public.lakes from source city
              - stops         removed, no longer served. The table in the database is not touched.

              12 layers unchanged.
            """;
        Assert.Equal(expected.ReplaceLineEndings("\n"), Describe(before, after));
    }

    [Fact]
    public void The_whole_example_as_data()
    {
        var (before, after) = WholeExample();

        var changes = Compare(before, after);

        // No kind: whether a key that is set or goes away is "changed" is open.
        (ChangeKind? Kind, string Subject, string Path)[] expected =
        [
            (ChangeKind.Changed, "server", "limits.deadline"),
            (ChangeKind.Changed, "server", "limits.waiting_bytes"),
            (ChangeKind.Changed, "source city", "sources.city.connection"),
            (ChangeKind.Added, "source arch", "sources.arch"),
            (ChangeKind.Changed, "layers", "layers"),
            (ChangeKind.Changed, "parcels", "layers.parcels.title"),
            (ChangeKind.Added, "parcels", "layers.parcels.styles.default.rules[0]"),
            (ChangeKind.Changed, "parcels", "layers.parcels.styles.default.rules[1].fill"),
            (ChangeKind.Changed, "parcels", "layers.parcels.styles.default.rules[1].stroke.width"),
            (ChangeKind.Added, "parcels", "layers.parcels.styles.night"),
            (ChangeKind.Removed, "parcels", "layers.parcels.styles.outline"),
            (null, "roads", "layers.roads.filter.tunnel"),
            (ChangeKind.Changed, "roads", "layers.roads.styles.default.rules"),
            (null, "server", "layers.server.title"),
            (ChangeKind.Changed, "server", "layers.server.table"),
            (ChangeKind.Added, "lakes", "layers.lakes"),
            (ChangeKind.Removed, "stops", "layers.stops"),
        ];
        Assert.Equal(expected.Select(e => (e.Subject, e.Path)), changes.Select(c => (c.Subject, c.Path)));
        Assert.All(expected.Zip(changes), p => Assert.Equal(p.First.Kind ?? p.Second.Kind, p.Second.Kind));
        Assert.All(changes, c =>
            Assert.Equal(c.Path.Contains("rules[1]", StringComparison.Ordinal), c.OldRule is not null)
        );
        Assert.Equal(12, DocumentComparison.UnchangedLayers(Parse(before), Parse(after)));
    }

    [Fact]
    public void No_difference_word_for_word()
    {
        Assert.Equal(NoChange, Describe(Example.Text, "# another comment\n" + Example.Text));
        Assert.Equal(NoChange, Describe("version: 1\n", "version:   1\n"));
    }

    [Theory]
    [InlineData(0, "  0 layers unchanged.")]
    [InlineData(1, "  1 layer unchanged.")]
    [InlineData(2, "  2 layers unchanged.")]
    public void The_last_line_counts_the_unchanged_layers(int unchanged, string expected)
    {
        (string, string)[] same = [.. Enumerable.Range(0, unchanged).Select(i => ($"s{i}", "table: t"))];

        Assert.Equal(
            "  ~ a  table t -> u\n\n" + expected,
            Describe(Layers([.. same, ("a", "table: t")]), Layers([.. same, ("a", "table: u")]))
        );
    }

    // ---- numbers of rules ----

    [Fact]
    public void An_added_and_a_removed_rule_have_the_number_of_their_document()
    {
        string[] two = ["{ fill: \"#aa0000\" }", "{ fill: \"#bb0000\" }"];

        Assert.Equal(
            new Statement('~', "a", "style \"default\", rule 1 added: fill #cc0000"),
            Only(Rules(two), Rules(["{ fill: \"#cc0000\" }", .. two]))
        );
        Assert.Equal(
            new Statement('~', "a", "style \"default\", old rule 3 removed: when.class road, fill #d05040"),
            Only(Rules([.. two, "{ when: { class: road }, fill: \"#d05040\" }"]), Rules(two))
        );
    }

    [Fact]
    public void A_changed_rule_that_moved_says_both_numbers_and_one_that_did_not_move_says_one()
    {
        var lines = Statements(
            Describe(
                Rules("{ when: { c: x }, fill: \"#aa0000\" }", "{ fill: \"#bbaaaa\" }"),
                Rules(
                    "{ when: { c: y }, fill: \"#cc0000\" }",
                    "{ when: { c: x }, fill: \"#aa0000\" }",
                    "{ fill: \"#ddaaaa\" }"
                )
            )
        );

        Assert.Equal(
            [
                "style \"default\", rule 1 added: when.c y, fill #cc0000",
                "style \"default\", rule 3 (was 2): fill #bbaaaa -> #ddaaaa",
            ],
            lines.Select(l => l.Rest)
        );

        var still = Only(
            Rules("{ fill: \"#aa0000\" }", "{ fill: \"#bbaaaa\" }"),
            Rules("{ fill: \"#aa0000\" }", "{ fill: \"#ddaaaa\" }")
        );
        Assert.Equal("style \"default\", rule 2: fill #bbaaaa -> #ddaaaa", still.Rest);
    }

    [Fact]
    public void An_added_style_counts_its_rules()
    {
        const string one = "default: { rules: [{ fill: \"#aa0000\" }] }";
        static string With(string styles) => Layers(("a", $"table: t, styles: {{ {styles} }}"));

        Assert.Equal(
            new Statement('~', "a", "style \"night\" added: 1 rule"),
            Only(With(one), With(one + ", night: { rules: [{ fill: \"#bb0000\" }] }"))
        );
        Assert.Equal(
            new Statement('~', "a", "style \"night\" removed"),
            Only(With(one + ", night: { rules: [{ fill: \"#bb0000\" }] }"), With(one))
        );
    }

    /// <summary>
    /// An empty STYLES= is answered by the style "default", or by the first one (specification, section 2.1). A layer
    /// without styles gets one from the server, and Capabilities call it "default" too. The line stands after the keys of
    /// the layer and before the lines of its styles.
    /// </summary>
    [Theory]
    [InlineData("x", "y, x", "default style \"x\" -> \"y\"", "style \"y\" added: 1 rule")]
    [InlineData("x, y", "y", "default style \"x\" -> \"y\"", "style \"x\" removed")]
    [InlineData("default, x", "x", "default style \"default\" -> \"x\"", "style \"default\" removed")]
    [InlineData("x", "x, default", "default style \"x\" -> \"default\"", "style \"default\" added: 1 rule")]
    [InlineData("", "x", "default style \"default\" -> \"x\"", "style \"x\" added: 1 rule")]
    [InlineData("x", "", "default style \"x\" -> \"default\"", "style \"x\" removed")]
    [InlineData("x, y", "x, z, y", "style \"z\" added: 1 rule")]
    [InlineData("default, x", "y, default, x", "style \"y\" added: 1 rule")]
    [InlineData("", "default", "style \"default\" added: 1 rule")]
    public void Another_style_by_default_has_its_own_line(string before, string after, params string[] expected)
    {
        static string With(string table, string names)
        {
            var styles = names
                .Split(", ", StringSplitOptions.RemoveEmptyEntries)
                .Select(n => $"{n}: {{ rules: [{{ symbol: {{ shape: circle, fill: \"#aa0000\" }} }}] }}");
            return Layers(
                ("a", $"table: {table}" + (names.Length == 0 ? "" : $", styles: {{ {string.Join(", ", styles)} }}"))
            );
        }

        Assert.Equal(
            ["table t -> u", .. expected],
            Statements(Describe(With("t", before), With("u", after))).Select(l => l.Rest)
        );
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(1, " (read by 1 layer)")]
    [InlineData(2, " (read by 2 layers)")]
    public void A_source_with_another_connection_says_how_many_layers_read_it(int layers, string end)
    {
        (string, string)[] same = [.. Enumerable.Range(0, layers).Select(i => ($"s{i}", "table: t"))];
        var before = Layers(same);
        var after = before.Replace("env:CITY_DB", "env:B", StringComparison.Ordinal);

        Assert.Equal(new Statement('~', "source city", "connection env:CITY_DB -> env:B" + end), Only(before, after));
    }

    // ---- values as in the document ----

    [Theory]
    [InlineData("title: Old name", "title: \"Yeni ad İıŞş\"", "title \"Old name\" -> \"Yeni ad İıŞş\"$")]
    [InlineData("title: X", "abstract: \"Long text\", title: X", "abstract \\(not set\\) -> \"?Long text\"?")]
    [InlineData("title: X", "title: X, table: public.other", "table t -> public\\.other")]
    [InlineData("geometry: geom", "title: a", "geometry \"?geom\"? -> \\(not set\\)")]
    [InlineData("title: a", "srid: 5254", "srid \\(not set\\) -> 5254")]
    [InlineData("srid: 5254", "title: a", "srid 5254 -> \\(not set\\)")]
    [InlineData("key: [a, b]", "key: [b, a]", "key \\[\"?a\"?, \"?b\"?\\] -> \\[\"?b\"?, \"?a\"?\\]$")]
    [InlineData("properties: [a, b]", "properties: []", "properties \\[\"?a\"?, \"?b\"?\\] -> \\[\\]$")]
    [InlineData("properties: [a, b]", "title: a", "properties \\[\"?a\"?, \"?b\"?\\] -> \\(not set\\)$")]
    [InlineData(
        "extent: [1, 2, 3.5, 4]",
        "extent: [-1, 2, 3.5, 4]",
        "extent \\[1, 2, 3\\.5, 4\\] -> \\[-1, 2, 3\\.5, 4\\]"
    )]
    [InlineData("services: [wfs]", "services: [wms, wfs]", "services \\[wfs\\] -> \\[wms, wfs\\]")]
    [InlineData("refresh: 90m", "refresh: 6h", "refresh 90m -> 6h$")]
    [InlineData("refresh: 24h", "refresh: 48h", "refresh 1d -> 2d$")]
    [InlineData("refresh: 36h", "refresh: 7200s", "refresh 36h -> 2h$")]
    [InlineData("table: s.a", "table: S.A", "table s\\.a -> S\\.A$")]
    [InlineData("overview: off", "title: a", "overview off -> auto")]
    [InlineData("overview: off", "overview: { finest: 12 }", "overview(\\.finest)? .*off.* -> .*12")]
    [InlineData("filter: { tunnel: false }", "title: a", "filter\\.tunnel false -> \\(not set\\)$")]
    [InlineData("filter: { c: x }", "filter: { c: \"disputed\" }", "filter\\.c x -> disputed$")]
    [InlineData("filter: { c: x }", "filter: { c: null }", "filter\\.c x -> null$")]
    public void A_value_of_a_layer_looks_as_in_the_document(string before, string after, string expected)
    {
        static string Complete(string body) =>
            Layers(("a", body.Contains("table:", StringComparison.Ordinal) ? body : "table: t, " + body));

        var line = Only(Complete(before), Complete(after));

        Assert.Equal(('~', "a"), (line.Sign, line.Subject));
        Assert.Matches("^" + expected, line.Rest);
    }

    [Theory]
    [InlineData(
        "opacity: 0.8, rules: [{ fill: \"#aa0000\" }]",
        "opacity: 0.35, rules: [{ fill: \"#aa0000\" }]",
        "opacity 0\\.8 -> 0\\.35$"
    )]
    [InlineData(
        "rules: [{ fill: \"#aa0000\" }]",
        "rules: [{ fill: \"#AA000080\" }]",
        "rule 1: fill #aa0000 -> #aa000080$"
    )]
    [InlineData(
        "rules: [{ fill: \"#aa0000\" }]",
        "rules: [{ fill: \"#aa0000\", scale: { to: 25000 } }]",
        "rule 1: scale.*\\(not set\\) -> .*\\b25000\\b"
    )]
    [InlineData(
        "rules: [{ fill: \"#aa0000\", scale: { from: 1000 } }]",
        "rules: [{ fill: \"#aa0000\", scale: { from: 2500 } }]",
        "rule 1: scale.*\\b1000\\b.* -> .*\\b2500\\b"
    )]
    [InlineData(
        "rules: [{ stroke: { color: \"#aa0000\", width: 0.1 } }]",
        "rules: [{ stroke: { color: \"#aa0000\", width: 0.7 } }]",
        "rule 1: stroke\\.width 0\\.1 -> 0\\.7$"
    )]
    [InlineData(
        "rules: [{ stroke: { color: \"#aa0000\", dash: [4, 3] } }]",
        "rules: [{ stroke: { color: \"#aa0000\", dash: [4, 3.3] } }]",
        "rule 1: stroke\\.dash \\[4, 3\\] -> \\[4, 3\\.3\\]$"
    )]
    [InlineData(
        "rules: [{ stroke: { color: \"#aa0000\", casing: { color: \"#000000\" } } }]",
        "rules: [{ stroke: { color: \"#aa0000\", casing: { color: \"#000000\", width: 2 } } }]",
        "rule 1: stroke\\.casing\\.width 1 -> 2$"
    )]
    [InlineData(
        "rules: [{ symbol: { shape: circle, fill: \"#aa0000\" } }]",
        "rules: [{ symbol: { shape: square, fill: \"#aa0000\" } }]",
        "rule 1: symbol\\.shape circle -> square$"
    )]
    [InlineData(
        "rules: [{ symbol: { shape: circle, fill: \"#aa0000\" } }]",
        "rules: [{ symbol: { shape: circle, size: 8, fill: \"#aa0000\" } }]",
        "rule 1: symbol\\.size 6 -> 8$"
    )]
    [InlineData(
        "rules: [{ when: { status: a }, fill: \"#aa0000\" }]",
        "rules: [{ when: { status: \"disputed\" }, fill: \"#aa0000\" }]",
        "rule 1: when\\.status a -> disputed$"
    )]
    public void A_value_of_a_style_looks_as_in_the_document(string before, string after, string expected)
    {
        var line = Only(Layers(("a", Style(before))), Layers(("a", Style(after))));

        Assert.Equal(('~', "a"), (line.Sign, line.Subject));
        Assert.Matches("^style \"default\"[,:]? " + expected, line.Rest);
    }

    /// <summary>Every column of a condition is named, and an operator with its value. How they are joined is open.</summary>
    [Fact]
    public void The_operators_of_a_condition_are_shown()
    {
        var lines = Statements(
            Describe(
                Layers(("a", "table: t, filter: { c: { gte: 17, lt: 25 } }")),
                Layers(("a", "table: t, filter: { c: { gte: 18, lt: 25 } }"))
            )
        );

        var line = Assert.Single(lines);
        Assert.StartsWith("filter.c", line.Rest);
        Assert.Matches(@"\bgte\b.*\b17\b.* -> .*\b18\b", line.Rest);
    }

    /// <summary>
    /// Every one of these conditions is another one, so every pair is a change whose two values have another text. The
    /// title changes too: a change that is left out must not hide behind it.
    /// </summary>
    [Fact]
    public void Two_different_conditions_never_have_the_same_text()
    {
        string[] conditions =
        [
            .. new[] { "eq", "ne", "gt", "gte", "lt", "lte" }.SelectMany(o =>
                new[] { $"\"{o} 5\"", $"\"{o} x\"", $"\"{o}\"", $"[\"{o} 5\"]" }
            ),
            .. new[] { "ne", "gt", "gte", "lt", "lte" }.SelectMany(o =>
                new[] { $"{{ {o}: 5 }}", $"{{ {o}: x }}", $"{{ {o}: \"5\" }}" }
            ),
            "5",
            "5.0",
            "\"5\"",
            "[5]",
            "\"[5]\"",
            "[5, 5]",
            "[\"5, 5\"]",
            "true",
            "\"true\"",
            "null",
            "\"null\"",
            "\"~\"",
            "\"\"",
            "\"(not set)\"",
            "\"(not described)\"",
            "x",
            "\" x\"",
            "\"x \"",
            "\"x\\u00A0\"",
            "\"\\\"x\\\"\"",
            "\"x -> y\"",
            "\"x, ne y\"",
            "{ eq: x, ne: y }",
            "{ gte: 5, lt: 9 }",
            "\"gte 5, lt 9\"",
        ];
        var documents = conditions
            .Select((c, i) => Parse(Layers(("a", $"table: t, title: T{i}, filter: {{ c: {c} }}"))))
            .ToArray();
        Assert.Equal(conditions.Length, documents.Select(d => d.Digest).Distinct().Count());

        for (var i = 0; i < documents.Length; i++)
        {
            for (var j = 0; j < documents.Length; j++)
            {
                if (i == j)
                {
                    continue;
                }

                var changes = DocumentComparison.Compare(documents[i], documents[j]);
                Assert.True(
                    changes.Length == 2
                        && changes[1].Path == "layers.a.filter.c"
                        && changes[1].Before != changes[1].After,
                    $"{conditions[i]} -> {conditions[j]}: {string.Join("; ", changes)}"
                );
            }
        }
    }

    [Theory]
    [InlineData("ne x", "\"ne x\"")]
    [InlineData("gt 5", "\"gt 5\"")]
    [InlineData("gte 5", "\"gte 5\"")]
    [InlineData("lt 1.5", "\"lt 1.5\"")]
    [InlineData("lte 5", "\"lte 5\"")]
    [InlineData("(not set)", "\"(not set)\"")]
    [InlineData("~", "\"~\"")]
    [InlineData(" x", "\" x\"")]
    [InlineData("x ", "\"x \"")]
    [InlineData("a -> b", "\"a -> b\"")]
    [InlineData("net", "net")] // starts like an operator, but is another word
    [InlineData("ne", "ne")]
    [InlineData("gte5", "gte5")]
    [InlineData("a ne b", "a ne b")]
    [InlineData("a->b", "a->b")]
    [InlineData("(old)", "(old)")]
    [InlineData("a ~ b", "a ~ b")]
    public void A_text_that_could_be_read_in_another_way_is_quoted(string value, string shown)
    {
        Assert.Equal(
            $"filter.c (not set) -> {shown}",
            Only(Layers(("a", "table: t")), Layers(("a", $"table: t, filter: {{ c: \"{value}\" }}"))).Rest
        );
        Assert.Equal(
            $"geometry (not set) -> {shown}",
            Only(Layers(("a", "table: t")), Layers(("a", $"table: t, geometry: \"{value}\""))).Rest
        );
    }

    /// <summary>The name of a column inside a key is quoted by the same rule as a value.</summary>
    [Theory]
    [InlineData("a -> b", "\"a -> b\"")]
    [InlineData("x 1 -> 2, title", "\"x 1 -> 2, title\"")]
    [InlineData("ne x", "\"ne x\"")]
    [InlineData("~", "\"~\"")]
    [InlineData(" x", "\" x\"")]
    [InlineData("x ", "\"x \"")]
    [InlineData("5", "\"5\"")]
    [InlineData("true", "\"true\"")]
    [InlineData("Bina Adı", "Bina Adı")]
    [InlineData("a.b]c[0", "\"a.b]c[0\"")]
    [InlineData("a.b", "a.b")]
    public void The_name_of_a_column_in_a_key_is_quoted_like_a_value(string column, string shown)
    {
        static string When(string column, int value) => $"{{ when: {{ \"{column}\": {value} }}, fill: \"#aa0000\" }}";

        Assert.Equal(
            $"filter.{shown} 1 -> 2",
            Only(
                Layers(("a", $"table: t, filter: {{ \"{column}\": 1 }}")),
                Layers(("a", $"table: t, filter: {{ \"{column}\": 2 }}"))
            ).Rest
        );
        Assert.Equal(
            $"style \"default\", rule 1: when.{shown} 1 -> 2",
            Only(Rules(When(column, 1)), Rules(When(column, 2))).Rest
        );
        Assert.Equal(
            $"style \"default\", rule 2 added: when.{shown} 1, fill #aa0000",
            Only(Rules("{ fill: \"#bb0000\" }"), Rules("{ fill: \"#bb0000\" }", When(column, 1))).Rest
        );
    }

    /// <summary>The largest unit that divides the value, never rounded. Bytes may carry their unit or not.</summary>
    [Theory]
    [InlineData("deadline: 10s", "deadline: 1500ms", "deadline 10s -> 1500ms")]
    [InlineData("deadline: 10000ms", "deadline: 90s", "deadline 10s -> 90s")]
    [InlineData("deadline: 60s", "deadline: 120s", "deadline 1m -> 2m")]
    [InlineData("deadline: 5m", "deadline: 300001ms", "deadline 5m -> 300001ms")]
    [InlineData("live_rows: 2000000", "live_rows: 3000000", "live_rows 2000000 -> 3000000")]
    [InlineData("waiting_bytes: 128MB", "waiting_bytes: 256mb", "waiting_bytes 128MB -> 256MB")]
    [InlineData("waiting_bytes: 1536KB", "waiting_bytes: 2048KB", "waiting_bytes 1536KB -> 2MB")]
    [InlineData("waiting_bytes: 1024MB", "waiting_bytes: 1025MB", "waiting_bytes 1GB -> 1025MB")]
    [InlineData("waiting_bytes: 1500", "waiting_bytes: 134217729B", "waiting_bytes 1500B? -> 134217729B?")]
    [InlineData("page_features: 10000", "page_features: 500", "page_features 10000 -> 500")]
    [InlineData(
        "page_features: 10000",
        "page_features: 10000, picture_side: 2048",
        @"picture_side \(not set\) -> 2048"
    )]
    public void A_limit_looks_as_in_the_document(string before, string after, string expected)
    {
        var line = Only(Head + $"limits: {{ {before} }}\n", Head + $"limits: {{ {after} }}\n");

        Assert.Equal(('~', "server"), (line.Sign, line.Subject));
        Assert.Matches($"^limits\\.{expected}$", line.Rest);
    }

    [Theory]
    [InlineData("title: City maps", "title", "City maps")]
    [InlineData("public_url: \"https://maps.example.org/gis\"", "public_url", "https://maps.example.org/gis")]
    [InlineData("trusted_proxies: [10.0.0.0/8, \"fd00::/8\"]", "trusted_proxies", "[10.0.0.0/8, fd00::/8]")]
    [InlineData("cors: [\"https://app.example.org\"]", "cors", "[https://app.example.org]")]
    [InlineData("crs: [\"EPSG:5254\", \"EPSG:2320\"]", "crs", "[EPSG:5254, EPSG:2320]")]
    public void A_value_of_the_server_looks_as_in_the_document(string server, string key, string value)
    {
        var line = Only(Head, Head + $"server: {{ {server} }}\n");

        Assert.Equal(('~', "server"), (line.Sign, line.Subject));
        Assert.Contains(key, line.Rest);
        Assert.EndsWith("-> " + value, line.Rest.Replace("\"", "", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("transfer: wkb", "transfer twkb -> wkb")]
    [InlineData("random_page_cost: 4", "random_page_cost 1.1 -> 4")]
    public void A_value_of_a_source_looks_as_in_the_document(string key, string expected)
    {
        var line = Only(Head, Head.Replace(" }", $", {key} }}", StringComparison.Ordinal));

        Assert.Equal(('~', "source city", expected), (line.Sign, line.Subject, line.Rest));
    }

    [Fact]
    public void An_added_and_a_removed_source_have_their_sign_and_say_nothing_about_tables()
    {
        var two = Head + "  lake_db: { type: postgis, connection: \"file:/run/lake\" }\n";

        var added = Only(Head, two);
        var removed = Only(two, Head);

        Assert.Equal(('+', "source lake_db"), (added.Sign, added.Subject));
        Assert.Equal("added: postgis, connection file:/run/lake", added.Rest);
        Assert.Equal(('-', "source lake_db"), (removed.Sign, removed.Subject));
        Assert.StartsWith("removed", removed.Rest);
        Assert.DoesNotContain("table", removed.Rest);
    }

    // ---- a window of 60 characters ----

    /// <summary>Characters first to last (from 0, last excluded) of a text in which every place can be recognised.</summary>
    private static string Part(int first, int last) =>
        string.Concat(Enumerable.Range(0, 20).Select(i => $"{(char)('a' + i)}123456789"))[first..last];

    private static string TitleLine(string before, string after) =>
        Only(Layers(("a", $"table: t, title: \"{before}\"")), Layers(("a", $"table: t, title: \"{after}\""))).Rest;

    /// <summary>Two titles that are equal up to one place. X and Y stand at that place, counted from 0.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(39)]
    [InlineData(40)]
    public void The_window_starts_at_the_beginning_if_the_difference_is_at_40_or_before(int at)
    {
        string Shown(char c) => Part(0, at) + c + Part(at + 1, 60);

        Assert.Equal(
            $"title \"{Shown('X')}...\" -> \"{Shown('Y')}...\"",
            TitleLine(Part(0, at) + "X" + Part(at + 1, 100), Part(0, at) + "Y" + Part(at + 1, 100))
        );
    }

    [Theory]
    [InlineData(41, 81, "...")]
    [InlineData(79, 119, "...")]
    [InlineData(80, 120, "")] // the window ends where the title ends
    [InlineData(119, 120, "")]
    public void Otherwise_the_window_starts_20_characters_before_the_difference(int at, int end, string rest)
    {
        string Shown(char c) => "..." + Part(at - 20, at) + c + Part(at + 1, end) + rest;

        Assert.Equal(
            $"title \"{Shown('X')}\" -> \"{Shown('Y')}\"",
            TitleLine(Part(0, at) + "X" + Part(at + 1, 120), Part(0, at) + "Y" + Part(at + 1, 120))
        );
    }

    [Fact]
    public void Sixty_characters_are_whole_and_one_more_is_cut()
    {
        Assert.Equal(
            $"title \"{Part(0, 59)}X\" -> \"{Part(0, 59)}Y\"",
            TitleLine(Part(0, 59) + "X", Part(0, 59) + "Y")
        );
        Assert.Equal($"title \"x\" -> \"{Part(0, 60)}\"", TitleLine("x", Part(0, 60)));
        Assert.Equal($"title \"x\" -> \"{Part(0, 60)}...\"", TitleLine("x", Part(0, 61)));
    }

    [Fact]
    public void A_short_value_has_the_window_of_the_long_one()
    {
        Assert.Equal($"title \"...{Part(25, 45)}\" -> \"...{Part(25, 85)}...\"", TitleLine(Part(0, 45), Part(0, 100)));
    }

    [Fact]
    public void An_escape_counts_as_one_character()
    {
        static string Abstract(string text) => Layers(("a", $"table: t, abstract: \"{text}\""));
        static string Times(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

        Assert.Equal(
            $"abstract \"{Times("\\u0009", 60)}...\" -> \"x\"",
            Only(Abstract(Times("\\t", 61)), Abstract("x")).Rest
        );
        Assert.Equal(
            $"abstract \"...{Times("\\\"", 20)}X\" -> \"...{Times("\\\"", 20)}Y\"",
            Only(Abstract(Times("\\\"", 70) + "X"), Abstract(Times("\\\"", 70) + "Y")).Rest
        );
    }

    /// <summary>60 characters of a list, quoted or not, and nothing after the three points.</summary>
    [Theory]
    [InlineData("properties: [{0}]")]
    [InlineData("filter: {{ c: [{0}] }}")]
    public void A_long_list_is_cut_too(string format)
    {
        var values = string.Join(", ", Enumerable.Range(0, 900).Select(i => $"column_{i}"));
        var body = "table: t, " + string.Format(CultureInfo.InvariantCulture, format, values);

        var line = Only(Layers(("a", "table: t")), Layers(("a", body)));

        Assert.Matches(@"^(properties|filter\.c) \(not set\) -> \[""?column_0.{50,51}\.\.\.$", line.Rest);
        Assert.Equal(63, line.Rest[(line.Rest.IndexOf(" -> ", StringComparison.Ordinal) + 4)..].Length);
    }

    private const string Cities =
        "Adana, Ankara, Antalya, Bursa, Denizli, Erzurum, Gaziantep, Istanbul, Izmir, Kayseri, Konya, Trabzon";

    /// <summary>A city more in a long list: the window goes to the first difference, at character 101, 61 and 9.</summary>
    [Theory]
    [InlineData("Van", "...seri, Konya, Trabzon]", "...seri, Konya, Trabzon, Van]")]
    [InlineData(
        "Hatay",
        "...Erzurum, Gaziantep, Istanbul, Izmir, Kayseri, Konya, Trabzon...",
        "...Erzurum, Gaziantep, Hatay, Istanbul, Izmir, Kayseri, Konya, ..."
    )]
    [InlineData(
        "Adiyaman",
        "[Adana, Ankara, Antalya, Bursa, Denizli, Erzurum, Gaziantep,...",
        "[Adana, Adiyaman, Ankara, Antalya, Bursa, Denizli, Erzurum, ..."
    )]
    public void A_changed_condition_shows_the_place_of_the_difference(string more, string before, string after)
    {
        Assert.Equal(
            $"filter.city {before} -> {after}",
            Only(
                Layers(("a", $"table: t, filter: {{ city: [{Cities}] }}")),
                Layers(("a", $"table: t, filter: {{ city: [{Cities}, {more}] }}"))
            ).Rest
        );
        Assert.Equal(
            $"style \"default\", rule 1: when.city {before} -> {after}",
            Only(
                Rules($"{{ when: {{ city: [{Cities}] }}, fill: \"#aa0000\" }}"),
                Rules($"{{ when: {{ city: [{Cities}, {more}] }}, fill: \"#aa0000\" }}")
            ).Rest
        );
    }

    /// <summary>Who may call the server from a browser, and whose headers are believed: every entry is shown.</summary>
    [Theory]
    [InlineData("cors", "https://a{0}.example.org")]
    [InlineData("trusted_proxies", "10.0.{0}.0/24")]
    public void The_lists_that_matter_for_security_are_never_cut(string key, string entry)
    {
        string[] entries =
        [
            .. Enumerable.Range(1, 40).Select(i => string.Format(CultureInfo.InvariantCulture, entry, i)),
        ];
        string With(IEnumerable<string> list) =>
            Head + $"server: {{ {key}: [{string.Join(", ", list.Select(e => $"\"{e}\""))}] }}\n";

        Assert.Equal(
            $"server.{key} [{string.Join(", ", entries[..30])}] -> [{string.Join(", ", entries)}]",
            Only(With(entries[..30]), With(entries)).Rest
        );
        Assert.Equal($"server.{key} [] -> [{string.Join(", ", entries)}]", Only(Head, With(entries)).Rest);
    }

    [Fact]
    public void Another_list_of_the_server_is_cut()
    {
        var crs = string.Join(", ", Enumerable.Range(2000, 20).Select(i => $"\"EPSG:{i}\""));

        Assert.Equal(
            "server.crs [] -> [EPSG:2000, EPSG:2001, EPSG:2002, EPSG:2003, EPSG:2004, EPSG...",
            Only(Head, Head + $"server: {{ crs: [{crs}] }}\n").Rest
        );
    }

    [Fact]
    public void The_line_of_a_removed_rule_is_cut_from_its_start()
    {
        const string rule =
            "{ when: { class: [motorway, trunk, primary], kind: bridge }, scale: { from: 1000, to: 50000 }, fill: \"#d05040\" }";

        Assert.Equal(
            "style \"default\", old rule 2 removed: when.class [motorway, primary, trunk], when.kind bridge, sca...",
            Only(Rules("{ fill: \"#aa0000\" }", rule), Rules("{ fill: \"#aa0000\" }")).Rest
        );
    }

    /// <summary>
    /// The window starts at 0. It is open whether it holds the value of the condition, so that the fill still
    /// follows, or everything after "added: ". Both are accepted.
    /// </summary>
    [Fact]
    public void The_line_of_an_added_rule_with_a_long_condition_is_cut()
    {
        var added = $"{{ when: {{ c: {Part(0, 200)} }}, fill: \"#cc0000\" }}";

        var line = Only(Rules("{ fill: \"#aa0000\" }"), Rules("{ fill: \"#aa0000\" }", added));

        const string start = "style \"default\", rule 2 added: when.c ";
        Assert.Contains(
            line.Rest,
            new[] { $"{start}{Part(0, 60)}..., fill #cc0000", $"{start}{Part(0, 60 - "when.c ".Length)}..." }
        );
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void A_cut_never_leaves_half_a_character(int shift)
    {
        var title = new string('x', shift) + string.Concat(Enumerable.Repeat("\ud83d\ude00", 200));

        var line = TitleLine("y", title);

        Assert.EndsWith("\ud83d\ude00...\"", line);
        Assert.DoesNotContain(line.EnumerateRunes(), r => r == System.Text.Rune.ReplacementChar);
    }

    // ---- every line has its sign and its subject ----

    [Fact]
    public void Subjects_are_padded_to_the_longest_one_but_not_beyond_24_characters()
    {
        static string[] Lines(string name) =>
            Body(
                Describe(
                    Layers((name, "table: t"), ("b", "table: t")),
                    Layers((name, "table: u, srid: 4326"), ("b", "table: u"))
                )
            );

        var (n23, n24, n25) = (new string('n', 23), new string('n', 24), new string('n', 25));
        Assert.Equal(
            [
                $"  ~ {n23}  table t -> u",
                $"  ~ {n23}  srid (not set) -> 4326",
                $"  ~ b{new string(' ', 22)}  table t -> u",
            ],
            Lines(n23)
        );
        Assert.Equal(
            [
                $"  ~ {n24}  table t -> u",
                $"  ~ {n24}  srid (not set) -> 4326",
                $"  ~ b{new string(' ', 23)}  table t -> u",
            ],
            Lines(n24)
        );
        Assert.Equal(
            [
                $"  ~ {n25}  table t -> u",
                $"  ~ {n25}  srid (not set) -> 4326",
                $"  ~ b{new string(' ', 23)}  table t -> u",
            ],
            Lines(n25)
        );
    }

    [Fact]
    public void Layers_called_like_another_subject_are_shown_as_layers()
    {
        var before = Layers(("server", "table: t"), ("source", "table: t"), ("layer", "table: t"), ("b", "table: t"));
        var after =
            Layers(("b", "table: t"), ("source", "table: u"), ("layers", "table: t"), ("layer", "table: u"))
            + "server: { title: New }\n";

        Assert.Equal(
            """
              ~ server        title "Mapvolt" -> "New"
              ~ layers        order changed. Capabilities list the layers in the new order.
              ~ layer source  table t -> u
              + layer layers  added: table t from source city
              ~ layer         table t -> u
              - layer server  removed, no longer served. The table in the database is not touched.

              1 layer unchanged.
            """.ReplaceLineEndings("\n"),
            Describe(before, after).Replace("server.title", "title", StringComparison.Ordinal) // both are possible
        );
    }

    // ---- escapes ----

    /// <summary>The text stands in a YAML string in double quotes, where \u202E and the others are escapes too.</summary>
    [Theory]
    [InlineData(@"a\nb", @"a\u000Ab")]
    [InlineData(@"a\r\nb", @"a\u000D\u000Ab")]
    [InlineData(@"a\tb", @"a\u0009b")]
    [InlineData(@"a\u202Eb", @"a\u202Eb")] // format: turns the direction of the line
    [InlineData(@"a\u200Bb", @"a\u200Bb")] // format: no width
    [InlineData(@"a\u00ADb", @"a\u00ADb")] // format: soft hyphen
    [InlineData(@"a\uFEFFb", @"a\uFEFFb")] // format: byte order mark
    [InlineData(@"a\u2028b", @"a\u2028b")]
    [InlineData(@"a\u2029b", @"a\u2029b")]
    [InlineData(@"a\uE000b", @"a\uE000b")] // private use
    [InlineData(@"a\u00A0b", @"a\u00A0b")] // a space that does not break
    [InlineData(@"a\u2003b", @"a\u2003b")] // a wide space
    [InlineData(@"a\u202Fb", @"a\u202Fb")]
    [InlineData(@"a\u3000b", @"a\u3000b")]
    [InlineData("a b  c", "a b  c")] // the plain one stays
    [InlineData(@"a\U000E0041b", @"a\U000E0041b")] // format, beyond the BMP
    [InlineData(@"a\U000F0000b", @"a\U000F0000b")] // private use, beyond the BMP
    [InlineData(@"a\\b", @"a\\b")]
    [InlineData(@"a\\u202Eb", @"a\\u202Eb")] // six typed characters are not the character
    [InlineData(@"a\""b", @"a\""b")]
    [InlineData(@"x\n  - b  removed, no longer served.", @"x\u000A  - b  removed, no longer served.")]
    [InlineData("İıŞşĞğ é \u65e5 \ud83d\ude00", "İıŞşĞğ é \u65e5 \ud83d\ude00")] // letters and symbols stay
    public void An_abstract_is_escaped(string yaml, string shown)
    {
        var line = Only(Layers(("a", "table: t")), Layers(("a", $"table: t, abstract: \"{yaml}\"")));

        Assert.Equal($"abstract (not set) -> \"{shown}\"", line.Rest);
    }

    [Fact]
    public void A_space_that_does_not_break_looks_different_from_a_plain_one()
    {
        Assert.Equal(@"title ""a b"" -> ""a\u00A0b""", TitleLine("a b", @"a\u00A0b"));
        Assert.Equal(
            @"filter.c a b -> a\u00A0b",
            Only(
                Layers(("a", "table: t, filter: { c: \"a b\" }")),
                Layers(("a", "table: t, filter: { c: \"a\\u00A0b\" }"))
            ).Rest
        );
    }

    /// <summary>
    /// Half a surrogate pair cannot come from a file in UTF-8, but a caller may pass one. The digest is made of UTF-8,
    /// where every lone half is the same, so two of them are no difference.
    /// </summary>
    [Fact]
    public void A_lone_surrogate_is_escaped_and_another_one_in_its_place_is_no_change()
    {
        static string Titled(string title) => Layers(("a", $"table: t, title: \"{title}\""));
        var (one, other) = (((char)0xd800).ToString(), ((char)0xd801).ToString());

        Assert.Equal("title \"b\" -> \"a\\uD800c\"", Only(Titled("b"), Titled("a" + one + "c")).Rest);
        Assert.Equal(Parse(Titled(one)).Digest, Parse(Titled(other)).Digest);
        Assert.Equal(NoChange, Describe(Titled(one), Titled(other)));
    }

    /// <summary>Other control characters are refused in texts, but not in the value of a condition.</summary>
    [Theory]
    [InlineData("filter: { c: \"\\e[31mred\" }", @"\u001B[31mred")]
    [InlineData("filter: { c: \"a\\0b\" }", @"a\u0000b")]
    [InlineData("filter: { c: \"a\\x7fb\" }", @"a\u007Fb")]
    [InlineData("filter: { c: \"a\\x9bb\" }", @"a\u009Bb")]
    [InlineData("filter: { c: \"a\\Nb\" }", @"a\u0085b")]
    [InlineData("filter: { c: [\"a\\nb\", x] }", @"a\u000Ab")]
    [InlineData("filter: { \"a\\u202Eb\": 1 }", @"filter.a\u202Eb")]
    [InlineData("geometry: \"a\\u202Eb\"", @"a\u202Eb")]
    [InlineData("filter: { c: \"a\\u00A0b\" }", @"a\u00A0b")]
    [InlineData("filter: { \"a\\u00A0b\": 1 }", @"filter.a\u00A0b")]
    [InlineData("key: [\"a\\u202Eb\"]", @"a\u202Eb")]
    [InlineData("properties: [\"a\\\\b\"]", @"a\\b")]
    public void A_name_or_a_value_is_escaped_wherever_it_stands(string body, string shown)
    {
        var text = Describe(Layers(("a", "table: t")), Layers(("a", "table: t, " + body)));

        Assert.DoesNotContain(text, c => c != '\n' && c > '~' || char.IsControl(c) && c != '\n');
        Assert.Contains(shown, Assert.Single(Statements(text)).Rest);
    }

    [Fact]
    public void Names_in_other_lines_are_escaped()
    {
        var before = Layers(("a", Style("rules: [{ fill: \"#aa0000\" }]")));
        var after = Layers(
                ("a", Style("rules: [{ fill: \"#aa0000\" }, { when: { c: \"v\\u202E\" }, fill: \"#bb0000\" }]")),
                ("b", "table: \"t\\u202Eb\"")
            )
            .Replace(
                "layers:",
                "  s: { type: postgis, connection: \"file:/x\\u202Eb\" }\nlayers:",
                StringComparison.Ordinal
            );

        Assert.Equal(
            [
                @"added: postgis, connection file:/x\u202Eb",
                @"style ""default"", rule 2 added: when.c v\u202E, fill #bb0000",
                @"added: table t\u202Eb from source city",
            ],
            Statements(Describe(before, after)).Select(s => s.Rest)
        );
    }

    [Fact]
    public void What_the_text_adds_is_ASCII()
    {
        var all = Describe("version: 1\n", Example.Text) + Describe(Example.Text, "version: 1\n");
        var (before, after) = WholeExample();

        Assert.DoesNotContain(all + Describe(before, after) + Describe(after, before, 3), c => c > '~');
    }

    // ---- too many lines ----

    private static (string Before, string After) Many(int changed, int removed, int unchanged = 0)
    {
        var same = Enumerable.Range(0, unchanged).Select(i => ($"s{i:d4}", "table: t")).ToArray();
        return (
            Layers([
                .. same,
                .. Enumerable.Range(0, changed).Select(i => ($"c{i:d4}", "table: t")),
                .. Enumerable.Range(0, removed).Select(i => ($"r{i:d4}", "table: t")),
            ]),
            Layers([.. same, .. Enumerable.Range(0, changed).Select(i => ($"c{i:d4}", "table: u"))])
        );
    }

    [Fact]
    public void Five_thousand_lines_are_a_hundred_and_the_number_of_the_rest()
    {
        var (before, after) = Many(5000, 0);

        var text = Describe(before, after);

        Assert.Equal(
            Enumerable.Range(0, 100).Select(i => new Statement('~', $"c{i:d4}", "table t -> u")),
            Statements(text)
        );
        Assert.Equal("  ... and 4,900 more lines.", More(text));
    }

    [Fact]
    public void Exactly_the_limit_is_shown_whole_and_one_more_is_not()
    {
        var (before, after) = Many(5, 0);

        Assert.Null(More(Describe(before, after, 5)));
        Assert.Null(More(Describe(before, after, int.MaxValue)));
        Assert.Equal(5, Statements(Describe(before, after, 5)).Count);

        var cut = Describe(before, after, 4);
        Assert.Equal(4, Statements(cut).Count);
        Assert.Equal("  ... and 1 more line.", More(cut));
        Assert.Equal(
            "  ~ c0000  table t -> u\n  ... and 4 more lines.\n\n  0 layers unchanged.",
            Describe(before, after, 1)
        );
    }

    [Theory]
    [InlineData(
        4963,
        37,
        "  ... and 4,900 more lines (37 removed layers among them: r0000, r0001, r0002, r0003, r0004, ...)."
    )]
    [InlineData(
        90,
        47,
        "  ... and 37 more lines (37 removed layers among them: r0010, r0011, r0012, r0013, r0014, ...)."
    )]
    [InlineData(
        0,
        1600,
        "  ... and 1,500 more lines (1,500 removed layers among them: r0100, r0101, r0102, r0103, r0104, ...)."
    )]
    [InlineData(100, 1, "  ... and 1 more line (1 removed layer among them: r0000).")]
    [InlineData(101, 1, "  ... and 2 more lines (1 removed layer among them: r0000).")]
    [InlineData(100, 2, "  ... and 2 more lines (2 removed layers among them: r0000, r0001).")]
    [InlineData(100, 5, "  ... and 5 more lines (5 removed layers among them: r0000, r0001, r0002, r0003, r0004).")]
    [InlineData(
        100,
        6,
        "  ... and 6 more lines (6 removed layers among them: r0000, r0001, r0002, r0003, r0004, ...)."
    )]
    [InlineData(112, 0, "  ... and 12 more lines.")]
    public void Removed_layers_behind_the_limit_are_counted_and_the_first_five_are_named(
        int changed,
        int removed,
        string expected
    )
    {
        var (before, after) = Many(changed, removed, unchanged: 2);

        var text = Describe(before, after);

        Assert.Equal(100, Statements(text).Count);
        Assert.Equal(Math.Max(0, 100 - changed), Statements(text).Count(s => s.Sign == '-'));
        Assert.EndsWith($"\n{expected}\n\n  2 layers unchanged.", text);
    }

    /// <summary>Only a removed layer counts as one. A style or a source that goes away is not a layer.</summary>
    [Fact]
    public void A_removed_source_or_style_behind_the_limit_is_not_counted_as_a_layer()
    {
        const string one = "default: { rules: [{ fill: \"#aa0000\" }] }";
        const string other = "x: { rules: [{ fill: \"#bb0000\" }] }";
        var before =
            Layers(("a", "table: t"), ("b", $"table: t, styles: {{ {one}, {other} }}")) + "server: { title: Old }\n";
        before = before.Replace(
            "layers:\n",
            "  gone: { type: postgis, connection: \"env:X\" }\nlayers:\n",
            StringComparison.Ordinal
        );
        var after = Layers(("a", "table: u"), ("b", $"table: t, styles: {{ {one} }}"));

        var text = Describe(before, after, 1);

        Assert.Equal("  ... and 3 more lines.", More(text));
    }

    [Fact]
    public void The_text_that_was_cut_starts_with_the_same_lines_and_counts_the_others()
    {
        var (before, after) = WholeExample();
        var whole = Statements(Describe(before, after));
        Assert.Equal(17, whole.Count);

        for (var limit = 1; limit < whole.Count; limit++)
        {
            var text = Describe(before, after, limit);

            Assert.Equal(whole.Take(limit), Statements(text));
            Assert.Equal(
                whole.Count - limit == 1
                    ? "  ... and 1 more line (1 removed layer among them: stops)."
                    : $"  ... and {whole.Count - limit} more lines (1 removed layer among them: stops).",
                More(text)
            );
        }
    }
}
