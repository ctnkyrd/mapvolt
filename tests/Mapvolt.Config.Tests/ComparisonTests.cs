using static Mapvolt.Config.Tests.ComparisonDocs;

namespace Mapvolt.Config.Tests;

/// <summary>The difference of two documents as data.</summary>
[Trait("Package", "Comparison")]
public sealed class ComparisonTests
{
    private const string Fill = "{ fill: \"#aa0000\" }";
    private const string FillB = "{ fill: \"#bb0000\" }";
    private const string FillC = "{ fill: \"#cc0000\" }";
    private const string FillD = "{ fill: \"#dd0000\" }";
    private const string RulesOfA = "layers.a.styles.default.rules";

    private static (ChangeKind, string, string)[] Names(IEnumerable<DocumentChange> changes) =>
        [.. changes.Select(c => (c.Kind, c.Subject, c.Path))];

    // ---- the digest decides ----

    [Fact]
    public void A_document_has_no_difference_to_itself()
    {
        Assert.Empty(Compare(Example.Text, Example.Text));
        Assert.Equal(3, DocumentComparison.UnchangedLayers(Parse(Example.Text), Parse(Example.Text)));
    }

    [Fact]
    public void Defaults_that_are_written_out_are_not_a_change()
    {
        var bare = Head + "layers:\n  a: { source: city, table: t }\n";
        var written = """
            version: 1
            server: { title: Mapvolt, trusted_proxies: [], cors: [], crs: [] }
            limits: { deadline: 10000ms, live_rows: 2000000, waiting_bytes: 128MB, page_features: 10000 }
            sources:
              city: { type: postgis, connection: "env:CITY_DB", transfer: twkb, random_page_cost: 1.1 }
            layers:
              a: { title: a, source: city, table: t, services: [wfs, wms], overview: auto }
            """;

        Assert.Empty(Compare(bare, written));
        Assert.Empty(Compare(written, bare));
    }

    [Theory]
    [InlineData("{ fill: \"#AA00FF\" }", "{ fill: \"#aa00ffff\" }")]
    [InlineData("{ stroke: { color: \"#aa00ff\" } }", "{ stroke: { width: 1.0, color: \"#aa00ff\" } }")]
    [InlineData("{ fill: \"#aa00ff\", when: { c: [x, y] } }", "{ when: { c: [y, x] }, fill: \"#aa00ff\" }")]
    [InlineData("{ fill: \"#aa00ff\", when: { c: x, d: 1 } }", "{ fill: \"#aa00ff\", when: { d: 1, c: x } }")]
    [InlineData("{ fill: \"#aa00ff\", when: { c: 1 } }", "{ fill: \"#aa00ff\", when: { c: { eq: 1 } } }")]
    [InlineData("{ fill: \"#aa00ff\", when: { c: null } }", "{ fill: \"#aa00ff\", when: { c: ~ } }")]
    [InlineData("{ fill: \"#aa00ff\", scale: { to: 5 } }", "{ fill: \"#aa00ff\", scale: { from: 0, to: 5e0 } }")]
    public void Two_writings_of_the_same_rule_are_not_a_change(string one, string other)
    {
        Assert.Equal(Parse(Rules(one)).Digest, Parse(Rules(other)).Digest);
        Assert.Empty(Compare(Rules(one), Rules(other)));
    }

    [Theory]
    [InlineData("extent: [0.0, 0, 1, 1]", "extent: [-0.0, -0, 1, 1]")]
    [InlineData("filter: { c: 0.0 }", "filter: { c: -0.0 }")]
    [InlineData("filter: { c: { gte: 0.0 } }", "filter: { c: { gte: -0e5 } }")]
    [InlineData("filter: { c: [0.0, 1] }", "filter: { c: [1, -.0] }")]
    [InlineData(
        "styles: { default: { opacity: 0, rules: [" + Fill + "] } }",
        "styles: { default: { opacity: -0.0, rules: [" + Fill + "] } }"
    )]
    [InlineData(
        "styles: { default: { rules: [{ fill: \"#aa0000\", scale: { from: 0, to: 5 } }] } }",
        "styles: { default: { rules: [{ fill: \"#aa0000\", scale: { from: -0.0, to: 5 } }] } }"
    )]
    public void Minus_zero_is_read_as_zero(string zero, string minus)
    {
        var (before, after) = (Layers(("a", "table: t, " + zero)), Layers(("a", "table: t, " + minus)));

        Assert.Equal(Parse(before).Digest, Parse(after).Digest);
        Assert.Empty(Compare(before, after));
    }

    /// <summary>Values that an equality of .NET calls equal, or that look the same when they are rounded.</summary>
    [Theory]
    [InlineData("server: { public_url: \"https://a.org\" }", "server: { public_url: \"https://a.org/\" }")]
    [InlineData("server: { public_url: \"https://a.org/x\" }", "server: { public_url: \"https://A.org/x\" }")]
    [InlineData("limits: { deadline: 10s }", "limits: { deadline: 10001ms }")]
    [InlineData("limits: { waiting_bytes: 128MB }", "limits: { waiting_bytes: 134217729 }")]
    [InlineData(
        "layers: { a: { extent: [0.1, 0, 1, 1] } }",
        "layers: { a: { extent: [0.10000000000000002, 0, 1, 1] } }"
    )]
    [InlineData("layers: { a: { refresh: 2h } }", "layers: { a: { refresh: 90m } }")]
    [InlineData("layers: { a: { filter: { c: 2 } } }", "layers: { a: { filter: { c: \"2\" } } }")]
    [InlineData("layers: { a: { filter: { c: 2 } } }", "layers: { a: { filter: { c: 2.0 } } }")]
    [InlineData("layers: { a: { filter: { c: true } } }", "layers: { a: { filter: { c: \"true\" } } }")]
    [InlineData("layers: { a: { filter: { c: [x] } } }", "layers: { a: { filter: { c: [x, x] } } }")]
    [InlineData("layers: { a: { filter: { c: x } } }", "layers: { a: { filter: { c: [x] } } }")]
    [InlineData("layers: { a: { filter: { c: null } } }", "layers: { a: { filter: { c: \"null\" } } }")]
    [InlineData("layers: { a: { properties: [] } }", "layers: { a: { title: a } }")]
    public void Every_other_digest_is_one_change_whose_two_values_can_be_told_apart(string before, string after)
    {
        static string Complete(string part) =>
            Head + part.Replace("{ a: { ", "{ a: { source: city, table: t, ", StringComparison.Ordinal) + "\n";

        Assert.NotEqual(Parse(Complete(before)).Digest, Parse(Complete(after)).Digest);
        var change = Assert.Single(Compare(Complete(before), Complete(after)));
        Assert.NotEqual(change.Before, change.After);
        var line = Assert.Single(Statements(Describe(Complete(before), Complete(after))));
        var values = line.Rest[(line.Rest.IndexOf(' ', StringComparison.Ordinal) + 1)..].Split(" -> ");
        Assert.Equal(2, values.Length);
        Assert.NotEqual(values[0], values[1]);
    }

    /// <summary>
    /// The default of the namespace comes from the public address, and the document does not fill it in. Written out it
    /// gives another digest, so it is a change: the digest decides.
    /// </summary>
    [Fact]
    public void A_default_that_the_document_does_not_know_is_a_change_when_it_is_written_out()
    {
        var before = "version: 1\nserver: { public_url: \"https://a.org\" }\n";

        var change = Assert.Single(Compare(before, before + "wfs: { namespace: \"https://a.org/features\" }\n"));

        Assert.Equal(("server", "wfs.namespace"), (change.Subject, change.Path));
        Assert.Contains("https://a.org/features", change.After);
    }

    [Fact]
    public void From_nothing_to_the_example_and_back_names_every_part()
    {
        var added = Compare("version: 1\n", Example.Text);
        var removed = Compare(Example.Text, "version: 1\n");

        Assert.Equal(
            ["layers.parcels", "layers.roads", "layers.stops", "sources.city"],
            added.Where(c => c.Kind == ChangeKind.Added && c.Subject != "server").Select(c => c.Path).Order()
        );
        Assert.Equal(
            ["layers.parcels", "layers.roads", "layers.stops", "sources.city"],
            removed.Where(c => c.Kind == ChangeKind.Removed && c.Subject != "server").Select(c => c.Path).Order()
        );
        string[] server =
        [
            "server.cors",
            "server.crs",
            "server.public_url",
            "server.title",
            "server.trusted_proxies",
            "wfs.namespace",
        ];
        Assert.Equal(server, added.Where(c => c.Subject == "server").Select(c => c.Path).Order());
        Assert.Equal(server, removed.Where(c => c.Subject == "server").Select(c => c.Path).Order());
        Assert.Equal(0, DocumentComparison.UnchangedLayers(Parse("version: 1\n"), Parse(Example.Text)));
    }

    // ---- order ----

    [Fact]
    public void The_server_comes_first_then_sources_then_layers_of_the_new_document_then_removed_layers_of_the_old()
    {
        var before =
            "version: 1\nsources:\n  s: { type: postgis, connection: \"env:S\" }\n  city: { type: postgis, connection: \"env:A\" }\nlayers:\n"
            + "  z_gone: { source: city, table: t }\n  m: { source: city, table: t }\n  a_gone: { source: city, table: t }\n  b: { source: city, table: t }\n  same: { source: city, table: t }\n";
        var after =
            "version: 1\nlayers:\n  z_new: { source: city, table: t }\n  m: { source: city, table: u }\n  a_new: { source: city, table: t }\n  b: { source: city, table: u }\n  same: { source: city, table: t }\n"
            + "sources:\n  city: { type: postgis, connection: \"env:B\" }\nlimits: { deadline: 20s }\n";

        var subjects = Compare(before, after).Select(c => c.Subject).ToList();

        Assert.Equal("server", subjects[0]);
        Assert.Equal(["source city", "source s"], subjects.Skip(1).Take(2).Order()); // the order of the sources is open
        Assert.Equal(["z_new", "m", "a_new", "b", "z_gone", "a_gone"], subjects.Skip(3));
    }

    /// <summary>The order of the table in section 1.2 of the specification.</summary>
    [Fact]
    public void The_keys_of_a_layer_come_in_the_order_of_the_specification_and_styles_after_them()
    {
        var after = Layers(
            (
                "a",
                "styles: { x: { rules: ["
                    + Fill
                    + "] } }, overview: off, refresh: 6h, properties: [p], services: [wfs], extent: [1, 2, 3, 4], "
                    + "filter: { c: 1 }, key: k, srid: 5254, geometry: g, table: u, abstract: About, title: New"
            )
        );

        Assert.Equal(
            [
                "title",
                "abstract",
                "table",
                "geometry",
                "srid",
                "key",
                "filter",
                "extent",
                "services",
                "properties",
                "refresh",
                "overview",
                "styles", // another style by default: "x" instead of the one the server makes
                "styles", // "x" is added
            ],
            Compare(Layers(("a", "table: t")), after).Select(c => c.Path.Split('.')[2])
        );
    }

    [Fact]
    public void Another_order_of_the_same_layers_is_one_change()
    {
        (string, string)[] layers = [.. Enumerable.Range(0, 6).Select(i => ($"l{i}", "table: t"))];

        var before = Layers(layers);
        var after = Layers([.. layers.Reverse()]);

        Assert.Equal([(ChangeKind.Changed, "layers", "layers")], Names(Compare(before, after)));
        Assert.Equal(6, DocumentComparison.UnchangedLayers(Parse(before), Parse(after)));
    }

    [Fact]
    public void A_layer_that_is_added_or_removed_in_the_middle_does_not_change_the_order_of_the_others()
    {
        var three = Layers(("a", "table: t"), ("x", "table: t"), ("b", "table: t"));
        var two = Layers(("a", "table: t"), ("b", "table: t"));

        Assert.Equal([(ChangeKind.Added, "x", "layers.x")], Names(Compare(two, three)));
        Assert.Equal([(ChangeKind.Removed, "x", "layers.x")], Names(Compare(three, two)));
        Assert.Equal(2, DocumentComparison.UnchangedLayers(Parse(two), Parse(three)));
        Assert.Equal(2, DocumentComparison.UnchangedLayers(Parse(three), Parse(two)));
    }

    [Fact]
    public void Another_order_and_another_table_are_two_changes()
    {
        var changes = Compare(
            Layers(("a", "table: t"), ("b", "table: t")),
            Layers(("b", "table: u"), ("a", "table: t"))
        );

        Assert.Equal(
            [(ChangeKind.Changed, "layers", "layers"), (ChangeKind.Changed, "b", "layers.b.table")],
            Names(changes)
        );
    }

    [Fact]
    public void The_order_of_sources_and_of_styles_with_a_default_means_nothing()
    {
        const string styles = "styles: { default: { rules: [" + Fill + "] }, x: { rules: [" + FillB + "] } }";
        const string turned = "styles: { x: { rules: [" + FillB + "] }, default: { rules: [" + Fill + "] } }";

        Assert.Empty(Compare(Layers(("a", "table: t, " + styles)), Layers(("a", "table: t, " + turned))));
    }

    [Fact]
    public void Without_a_default_style_another_first_style_is_one_change_of_the_styles()
    {
        const string styles = "styles: { x: { rules: [" + Fill + "] }, y: { rules: [" + FillB + "] } }";
        const string turned = "styles: { y: { rules: [" + FillB + "] }, x: { rules: [" + Fill + "] } }";

        var change = Assert.Single(Compare(Layers(("a", "table: t, " + styles)), Layers(("a", "table: t, " + turned))));

        Assert.Equal((ChangeKind.Changed, "a", "layers.a.styles"), (change.Kind, change.Subject, change.Path));
        Assert.Equal(("\"x\"", "\"y\""), (change.Before, change.After));
    }

    // ---- rules of a style have no name ----

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void One_rule_more_is_one_added_rule_and_one_less_is_one_removed_rule(int at)
    {
        string[] three = [Fill, FillB, FillC];
        var four = three.ToList();
        four.Insert(at, FillD);

        Assert.Equal([(ChangeKind.Added, "a", $"{RulesOfA}[{at}]")], Names(Compare(Rules(three), Rules([.. four]))));
        Assert.Equal([(ChangeKind.Removed, "a", $"{RulesOfA}[{at}]")], Names(Compare(Rules([.. four]), Rules(three))));
    }

    [Fact]
    public void A_rule_in_the_same_place_is_compared_key_by_key()
    {
        var before = Rules(Fill, "{ fill: \"#b08060\", stroke: { color: \"#604020\", width: 1 } }", FillC);
        var after = Rules(Fill, "{ fill: \"#a07050\", stroke: { color: \"#604020\", width: 1.5 } }", FillC);

        Assert.Equal(
            [
                (ChangeKind.Changed, "a", $"{RulesOfA}[1].fill"),
                (ChangeKind.Changed, "a", $"{RulesOfA}[1].stroke.width"),
            ],
            Names(Compare(before, after))
        );
    }

    [Fact]
    public void Two_neighbouring_rules_that_changed_stay_two_changed_rules()
    {
        Assert.Equal(
            [(ChangeKind.Changed, "a", $"{RulesOfA}[1].fill"), (ChangeKind.Changed, "a", $"{RulesOfA}[2].fill")],
            Names(Compare(Rules(Fill, FillB, FillC), Rules(Fill, "{ fill: \"#bb0001\" }", "{ fill: \"#cc0001\" }")))
        );
    }

    [Fact]
    public void One_rule_replaced_by_two_is_one_changed_and_one_added()
    {
        var changes = Compare(
            Rules(Fill, FillB, FillC),
            Rules(Fill, "{ fill: \"#bb0001\" }", "{ fill: \"#bb0002\" }", FillC)
        );

        Assert.Equal(2, changes.Length);
        Assert.Single(changes, c => c.Kind == ChangeKind.Changed && c.Path.EndsWith(".fill", StringComparison.Ordinal));
        Assert.Single(changes, c => c.Kind == ChangeKind.Added && c.Path.EndsWith(']'));
    }

    [Fact]
    public void Removed_rules_have_the_place_they_had()
    {
        Assert.Equal(
            [(ChangeKind.Removed, "a", $"{RulesOfA}[0]"), (ChangeKind.Removed, "a", $"{RulesOfA}[1]")],
            Names(Compare(Rules(Fill, FillB, FillC), Rules(FillC)))
        );
    }

    [Fact]
    public void One_of_two_equal_rules_that_goes_away_is_one_removed_rule()
    {
        Assert.Equal(
            [(ChangeKind.Removed, "a", $"{RulesOfA}[1]")],
            Names(Compare(Rules(Fill, Fill, FillB), Rules(Fill, FillB)))
        );
    }

    /// <summary>The equal rules at the end are matched before those between, so the first one is the new one.</summary>
    [Fact]
    public void A_rule_on_top_that_is_equal_to_another_one_is_one_line()
    {
        string[] two = [FillB, Fill];
        string[] three = [Fill, FillB, Fill];

        Assert.Equal([(ChangeKind.Added, "a", $"{RulesOfA}[0]")], Names(Compare(Rules(two), Rules(three))));
        Assert.Equal([(ChangeKind.Removed, "a", $"{RulesOfA}[0]")], Names(Compare(Rules(three), Rules(two))));
    }

    // ---- the condition and the scale say which rule it is, otherwise the look ----

    /// <summary>The order in which a removed and an added rule are named is open, so both sides are sorted.</summary>
    private static void AssertRules(string[] before, string[] after, params (ChangeKind, string, int?)[] expected) =>
        Assert.Equal(
            expected.Order(),
            Compare(Rules(before), Rules(after)).Select(c => (c.Kind, c.Path[RulesOfA.Length..], c.OldRule)).Order()
        );

    /// <summary>Also if some values are equal: here the colour of the line and, in the second case, the fill.</summary>
    [Theory]
    [InlineData("stroke: { color: \"#604020\", width: 3 }", "stroke: { color: \"#604020\", width: 2 }")]
    [InlineData(
        "fill: \"#aa0000\", stroke: { color: \"#604020\" }",
        "fill: \"#aa0000\", stroke: { color: \"#604020\", dash: [4, 3] }"
    )]
    [InlineData("stroke: { color: \"#604020\" }", "symbol: { shape: circle, fill: \"#d05040\" }")]
    public void A_rule_whose_condition_and_look_both_changed_is_one_removed_and_one_added_rule(
        string before,
        string after
    )
    {
        AssertRules(
            [$"{{ when: {{ class: road }}, {before} }}"],
            [$"{{ when: {{ class: path }}, {after} }}"],
            (ChangeKind.Removed, "[0]", null),
            (ChangeKind.Added, "[0]", null)
        );
        AssertRules(
            [$"{{ scale: {{ to: 5000 }}, {before} }}"],
            [$"{{ scale: {{ to: 9000 }}, {after} }}"],
            (ChangeKind.Removed, "[0]", null),
            (ChangeKind.Added, "[0]", null)
        );
    }

    [Fact]
    public void The_same_look_with_another_condition_and_scale_is_one_changed_rule() =>
        AssertRules(
            ["{ when: { class: road }, scale: { to: 5000 }, fill: \"#aa0000\" }"],
            ["{ when: { class: path }, scale: { to: 9000 }, fill: \"#aa0000\" }"],
            (ChangeKind.Changed, "[0].when.class", null),
            (ChangeKind.Changed, "[0].scale.to", null)
        );

    [Fact]
    public void Rules_with_the_same_look_are_paired_in_order() =>
        AssertRules(
            ["{ when: { c: 1 }, fill: \"#aa0000\" }", "{ when: { c: 2 }, fill: \"#aa0000\" }"],
            [
                "{ when: { c: 3 }, fill: \"#aa0000\" }",
                "{ when: { c: 4 }, fill: \"#aa0000\" }",
                "{ when: { c: 5 }, fill: \"#aa0000\" }",
            ],
            (ChangeKind.Changed, "[0].when.c", null),
            (ChangeKind.Changed, "[1].when.c", null),
            (ChangeKind.Added, "[2]", null)
        );

    /// <summary>Over the whole style: the rule between the two is equal and does not divide them.</summary>
    [Fact]
    public void A_rule_with_the_same_look_that_moved_behind_an_equal_one_is_a_changed_rule() =>
        AssertRules(
            ["{ when: { c: 1 }, fill: \"#aa0000\" }", "{ when: { c: 2 }, fill: \"#bb0000\" }"],
            ["{ when: { c: 2 }, fill: \"#bb0000\" }", "{ when: { c: 3 }, fill: \"#aa0000\" }"],
            (ChangeKind.Changed, "", null),
            (ChangeKind.Changed, "[1].when.c", 0)
        );

    /// <summary>Two rules exchange their looks. Each is still the rule for its condition, and nothing moved.</summary>
    [Fact]
    public void Two_rules_that_exchange_their_looks_are_two_changed_rules() =>
        AssertRules(
            ["{ when: { c: 1 }, fill: \"#aa0000\" }", "{ when: { c: 2 }, fill: \"#bb0000\" }"],
            ["{ when: { c: 1 }, fill: \"#bb0000\" }", "{ when: { c: 2 }, fill: \"#aa0000\" }"],
            (ChangeKind.Changed, "[0].fill", null),
            (ChangeKind.Changed, "[1].fill", null)
        );

    /// <summary>No condition is the same condition as no condition, and no scale the same scale.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("when: { class: road }, ")]
    [InlineData("scale: { from: 10, to: 5000 }, ")]
    public void The_same_condition_and_scale_is_one_changed_rule_without_any_other_equal_value(string same) =>
        AssertRules(
            [$"{{ {same}fill: \"#aa0000\" }}"],
            [$"{{ {same}symbol: {{ shape: circle, fill: \"#d05040\" }} }}"],
            (ChangeKind.Changed, "[0].fill", null),
            (ChangeKind.Changed, "[0].symbol.shape", null),
            (ChangeKind.Changed, "[0].symbol.size", null),
            (ChangeKind.Changed, "[0].symbol.fill", null)
        );

    /// <summary>The new rule looks more like the old one, but the old one is the rule for roads.</summary>
    [Fact]
    public void The_condition_counts_more_than_the_look()
    {
        const string look = "fill: \"#ff0000\", stroke: { color: \"#604020\", width: 1 }";

        AssertRules(
            [$"{{ when: {{ class: road }}, {look} }}"],
            [
                $"{{ when: {{ class: path }}, {look} }}",
                "{ when: { class: road }, fill: \"#0000ff\", stroke: { color: \"#333333\", width: 2 } }",
            ],
            (ChangeKind.Added, "[0]", null),
            (ChangeKind.Changed, "[1].fill", 0),
            (ChangeKind.Changed, "[1].stroke.color", 0),
            (ChangeKind.Changed, "[1].stroke.width", 0)
        );
    }

    [Fact]
    public void Rules_with_the_same_condition_are_paired_in_order() =>
        AssertRules(
            ["{ when: { c: 1 }, fill: \"#aa0000\" }", "{ when: { c: 1 }, fill: \"#bb0000\" }"],
            ["{ when: { c: 1 }, fill: \"#aa0001\" }", "{ when: { c: 1 }, fill: \"#bb0001\" }"],
            (ChangeKind.Changed, "[0].fill", null),
            (ChangeKind.Changed, "[1].fill", null)
        );

    /// <summary>The rule for c = 1 moved behind an equal one and got another colour. It is still the rule for c = 1.</summary>
    [Fact]
    public void A_rule_that_moved_behind_an_equal_one_and_changed_is_a_changed_rule() =>
        AssertRules(
            ["{ when: { c: 1 }, fill: \"#aa0000\" }", "{ when: { c: 2 }, fill: \"#bb0000\" }"],
            ["{ when: { c: 2 }, fill: \"#bb0000\" }", "{ when: { c: 1 }, fill: \"#aa0001\" }"],
            (ChangeKind.Changed, "", null),
            (ChangeKind.Changed, "[1].fill", 0)
        );

    [Fact]
    public void Changed_rules_that_changed_places_are_also_another_order() =>
        AssertRules(
            ["{ when: { c: 1 }, fill: \"#aa0000\" }", "{ when: { c: 2 }, fill: \"#bb0000\" }"],
            ["{ when: { c: 2 }, fill: \"#bb0001\" }", "{ when: { c: 1 }, fill: \"#aa0001\" }"],
            (ChangeKind.Changed, "", null),
            (ChangeKind.Changed, "[0].fill", 1),
            (ChangeKind.Changed, "[1].fill", 0)
        );

    /// <summary>
    /// A rule that is compared key by key is the one it was, not just the next one: in the example a new
    /// rule stands before the changed one, and here it stands after it.
    /// </summary>
    [Fact]
    public void A_new_rule_next_to_a_changed_one_is_the_added_one()
    {
        const string old = "{ fill: \"#b08060\", stroke: { color: \"#604020\", width: 1 } }";
        const string changed = "{ fill: \"#a07050\", stroke: { color: \"#604020\", width: 1 } }";
        const string added = "{ when: { c: x }, scale: { to: 5000 }, fill: \"#d05040\" }";

        var after = Compare(Rules(old), Rules(changed, added));
        var before = Compare(Rules(old), Rules(added, changed));

        Assert.Equal(
            [(ChangeKind.Changed, "a", $"{RulesOfA}[0].fill"), (ChangeKind.Added, "a", $"{RulesOfA}[1]")],
            Names(after)
        );
        Assert.Null(after[0].OldRule);
        Assert.Equal(
            [(ChangeKind.Added, "a", $"{RulesOfA}[0]"), (ChangeKind.Changed, "a", $"{RulesOfA}[1].fill")],
            Names(before)
        );
        Assert.NotNull(before[1].OldRule);
    }

    /// <summary>The first rule that matches wins, so the order of rules decides what is drawn.</summary>
    [Fact]
    public void Another_order_of_the_same_rules_is_one_change()
    {
        Assert.Equal([(ChangeKind.Changed, "a", RulesOfA)], Names(Compare(Rules(Fill, FillB), Rules(FillB, Fill))));
        Assert.Equal(
            [(ChangeKind.Changed, "a", RulesOfA)],
            Names(Compare(Rules(Fill, Fill, FillB, FillC), Rules(Fill, FillC, FillB, Fill)))
        );
    }

    [Fact]
    public void A_thousand_rules_are_compared()
    {
        string[] rules = [.. Enumerable.Range(0, 1000).Select(i => $"{{ fill: \"#{i:x6}\" }}")];

        Assert.Single(Compare(Rules(rules), Rules([.. rules.Reverse()])));
        Assert.Equal(1000, Compare(Rules(rules), Rules([.. rules.Select(r => r.Replace("#0", "#f"))])).Length);
    }

    // ---- no secret ----

    [Fact]
    public void A_connection_is_its_reference_and_comments_appear_nowhere()
    {
        var before = "# SECRETMARK password=one\n" + Head + "layers: {} # SECRETMARK\n";
        var after =
            "version: 1\n# SECRETMARK\nsources:\n  city: # SECRETMARK\n    type: postgis\n    connection: \"file:/run/secrets/city\" # SECRETMARK\n";

        var change = Assert.Single(Compare(before, after));

        Assert.Equal((ChangeKind.Changed, "source city"), (change.Kind, change.Subject));
        Assert.Equal("sources.city.connection", change.Path);
        Assert.Equal(("env:CITY_DB", "file:/run/secrets/city"), (change.Before, change.After));
        Assert.DoesNotContain("SECRETMARK", Describe(before, after));
    }

    // ---- another connection of a source ----

    /// <summary>The layers are counted in the new document: c is new, d is gone, e moved to the other source.</summary>
    [Fact]
    public void A_source_with_another_connection_counts_the_layers_that_read_it()
    {
        const string other = "  x: { type: postgis, connection: \"env:X\" }\n";
        static string With(string source, string head) => head + "layers:\n" + source;
        var before = With(
            "  a: { source: city, table: t }\n  d: { source: city, table: t }\n  e: { source: city, table: t }\n",
            Head + other
        );
        var after = With(
            "  a: { source: city, table: t }\n  c: { source: city, table: t }\n  e: { source: x, table: t }\n",
            Head.Replace("CITY_DB", "NEW_DB", StringComparison.Ordinal) + other
        );

        var changes = Compare(before, after);

        var connection = Assert.Single(changes, c => c.Path == "sources.city.connection");
        Assert.Equal(("env:CITY_DB", "env:NEW_DB", 2), (connection.Before, connection.After, connection.Layers));
        Assert.All(changes.Where(c => c != connection), c => Assert.Null(c.Layers));
    }

    // ---- names ----

    /// <summary>A layer may be called like another subject. The path tells them apart.</summary>
    [Fact]
    public void A_layer_called_server_or_source_is_a_layer()
    {
        var before = Layers(("server", "table: t"), ("source", "table: t"), ("layers", "table: t"));
        var after = Layers(("source", "table: u"), ("layers", "table: t")) + "server: { title: New }\n";

        Assert.Equal(
            [
                (ChangeKind.Changed, "server", "server.title"),
                (ChangeKind.Changed, "source", "layers.source.table"),
                (ChangeKind.Removed, "server", "layers.server"),
            ],
            Names(Compare(before, after))
        );
    }
}
