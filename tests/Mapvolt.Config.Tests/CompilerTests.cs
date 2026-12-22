using System.Collections.Immutable;
using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

public sealed class CompilerTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static ConfigurationDocument Parse(string text)
    {
        var result = ConfigurationDocument.Parse(text);
        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        return result.Document;
    }

    private static string Layer(string name, string table, string body = "") =>
        $"  {name}:\n    source: c\n    table: {table}\n{body}";

    private const string Head = "version: 1\nsources:\n  c: { type: postgis, connection: env:A }\nlayers:\n";

    private static FakeSource Source() =>
        new FakeSource().AddTable(
            "t",
            ("class", AttributeType.Text),
            ("lanes", AttributeType.Int32),
            ("big", AttributeType.Int64),
            ("ratio", AttributeType.Double),
            ("on", AttributeType.Boolean),
            ("day", AttributeType.Date),
            ("blob", AttributeType.Bytes),
            ("at", AttributeType.Instant),
            ("n", AttributeType.Decimal)
        );

    private static ValueTask<CompileResult> Compile(string text, FakeSource source) =>
        SnapshotCompiler.CompileAsync(Parse(text), 3, new FakeSources(source), new FakeProjection(), Ct);

    // ---- columns ----

    [Theory]
    [InlineData(
        "    filter: { clas: x }",
        8,
        15,
        "layers.a.filter.clas",
        "no column \"clas\" that the server may read. Did you mean \"class\""
    )]
    [InlineData("    key: [lanes, nope]", 8, 18, "layers.a.key[1]", "no column \"nope\"")]
    [InlineData("    properties: [class, nope]", 8, 25, "layers.a.properties[1]", "no column \"nope\"")]
    [InlineData(
        "    styles:\n      s:\n        rules:\n          - when: { Class: x }\n            fill: \"#ffffff\"",
        11,
        21,
        "layers.a.styles.s.rules[0].when.Class",
        "Did you mean \"class\""
    )]
    [InlineData(
        "    styles:\n      s:\n        rules:\n          - when: { class: [x, y], zzz: null }\n            fill: \"#ffffff\"",
        11,
        36,
        "layers.a.styles.s.rules[0].when.zzz",
        "no column \"zzz\""
    )]
    public async Task An_unknown_column_is_an_error_that_names_layer_table_and_column(
        string body,
        int line,
        int column,
        string path,
        string fragment
    )
    {
        var result = await Compile(Head + Layer("a", "t", body + "\n"), Source());

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.Equal((line, column), (error.Line, error.Column));
        Assert.Equal(path, error.Path);
        Assert.Contains(fragment, error.Message);
        Assert.Contains("layer a", error.Message);
        Assert.Contains("table t", error.Message);
    }

    [Theory]
    [InlineData("class: 5", "class", "text")]
    [InlineData("class: true", "class", "text")]
    [InlineData("class: [a, 1]", "class", "text")]
    [InlineData("lanes: two", "lanes", "whole numbers")]
    [InlineData("lanes: 1.5", "lanes", "whole numbers")]
    [InlineData("lanes: 3000000000", "lanes", "whole numbers")]
    [InlineData("big: 1.5", "big", "whole numbers")]
    [InlineData("ratio: fast", "ratio", "numbers")]
    [InlineData("n: x", "n", "numbers")]
    [InlineData("on: 1", "on", "true or false")]
    [InlineData("on: \"true\"", "on", "true or false")]
    [InlineData("day: \"31.05.2024\"", "day", "dates")]
    [InlineData("day: 20240531", "day", "dates")]
    [InlineData("at: yesterday", "at", "dates with a time and a time zone")]
    [InlineData("blob: x", "blob", "binary data")]
    public async Task A_value_that_cannot_match_the_column_is_an_error(string condition, string column, string words)
    {
        var result = await Compile(Head + Layer("a", "t", $"    filter: {{ {condition} }}\n"), Source());

        var error = Assert.Single(result.Errors);
        Assert.Contains("does not fit column", error.Message);
        Assert.Contains($"\"{column}\"", error.Message);
        Assert.Contains("layer a", error.Message);
        Assert.Contains($", which holds {words}. ", error.Message);
    }

    [Theory]
    [InlineData("class: x")]
    [InlineData("class: \"5\"")]
    [InlineData("lanes: 2")]
    [InlineData("lanes: { gte: 1, lt: 5 }")]
    [InlineData("big: [1, 2]")]
    [InlineData("ratio: 1")]
    [InlineData("ratio: { gt: 0.5 }")]
    [InlineData("n: 12")]
    [InlineData("on: false")]
    [InlineData("day: \"2024-05-31\"")]
    [InlineData("at: \"2024-05-31T13:30:00Z\"")]
    [InlineData("blob: null")]
    [InlineData("class: null")]
    public async Task A_value_that_matches_the_column_is_accepted(string condition)
    {
        var result = await Compile(Head + Layer("a", "t", $"    filter: {{ {condition} }}\n"), Source());

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
    }

    // ---- sources ----

    [Fact]
    public async Task A_layer_the_source_cannot_publish_is_an_error_with_the_text_of_the_source_and_all_layers_are_reported()
    {
        var source = new FakeSource
        {
            Behaviour = (layer, _) =>
                layer.Name.StartsWith("bad", StringComparison.Ordinal)
                    ? throw new MapvoltException(
                        ErrorKind.UnsupportedOperation,
                        $"Table {layer.Table} has no geometry column. Name the column in `geometry`."
                    )
                    : ValueTask.FromResult(FakeSource.Facts([])),
        };
        var text = Head + Layer("bad1", "x.one") + Layer("good", "x.two") + Layer("bad2", "x.three");

        var result = await Compile(text, source);

        Assert.False(result.IsValid);
        Assert.Equal(2, result.Errors.Length);
        Assert.Equal((5, 3), (result.Errors[0].Line, result.Errors[0].Column));
        Assert.Equal(
            "layers.bad1: Table x.one has no geometry column. Name the column in `geometry`.",
            result.Errors[0].Message
        );
        Assert.Equal(
            "layers.bad2: Table x.three has no geometry column. Name the column in `geometry`.",
            result.Errors[1].Message
        );
    }

    [Fact]
    public async Task A_source_that_does_not_answer_is_not_a_wrong_document()
    {
        var source = new FakeSource
        {
            Behaviour = (_, _) =>
                throw new MapvoltException(ErrorKind.SourceUnavailable, "The database does not answer."),
        };

        var thrown = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await Compile(Head + Layer("a", "t") + Layer("b", "t"), source)
        );

        Assert.Equal(ErrorKind.SourceUnavailable, thrown.Kind);
    }

    [Fact]
    public async Task A_busy_source_is_not_a_wrong_document_either_and_the_next_try_works()
    {
        // A statement timeout or a full connection pool: busy once, then fine.
        var calls = 0;
        var source = Source();
        source.Behaviour = (_, _) =>
            Interlocked.Increment(ref calls) == 1
                ? throw new MapvoltException(ErrorKind.Busy, "The database is busy. Try again in a moment.")
                : ValueTask.FromResult(FakeSource.Facts([]));
        var text = Head + Layer("a", "t");

        var thrown = await Assert.ThrowsAsync<MapvoltException>(async () => await Compile(text, source));
        var second = await Compile(text, source);

        Assert.Equal(ErrorKind.Busy, thrown.Kind);
        Assert.True(second.IsValid, string.Join("\n", second.Errors));
    }

    [Fact]
    public async Task A_source_that_does_not_answer_wins_over_errors_of_other_layers()
    {
        var source = new FakeSource
        {
            Behaviour = (layer, _) =>
                layer.Name == "down"
                    ? throw new MapvoltException(ErrorKind.SourceUnavailable, "The database does not answer.")
                    : throw new MapvoltException(ErrorKind.UnsupportedOperation, "No."),
        };

        var thrown = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await Compile(Head + Layer("bad", "t") + Layer("down", "t"), source)
        );

        Assert.Equal(ErrorKind.SourceUnavailable, thrown.Kind);
    }

    [Fact]
    public async Task Other_exceptions_of_a_source_are_not_turned_into_document_errors()
    {
        var source = new FakeSource { Behaviour = (_, _) => throw new InvalidOperationException("password=secret") };

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Compile(Head + Layer("a", "t"), source));
    }

    [Fact]
    public async Task A_cancelled_token_stops_the_compile()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var source = Source();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await SnapshotCompiler.CompileAsync(
                Parse(Head + Layer("a", "t")),
                1,
                new FakeSources(source),
                new FakeProjection(),
                cts.Token
            )
        );
        Assert.Equal(0, source.Calls);
    }

    [Fact]
    public async Task A_cancel_while_waiting_for_a_source_reaches_the_caller()
    {
        using var cts = new CancellationTokenSource();
        var source = Source();
        source.Delay = TimeSpan.FromSeconds(30);

        var task = SnapshotCompiler
            .CompileAsync(Parse(Head + Layer("a", "t")), 1, new FakeSources(source), new FakeProjection(), cts.Token)
            .AsTask();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task Layers_are_inspected_in_parallel_with_a_small_limit()
    {
        var text = new StringBuilder(Head);
        for (var i = 0; i < 60; i++)
        {
            text.Append(Layer($"l{i}", "t"));
        }

        var source = Source();
        source.Delay = TimeSpan.FromMilliseconds(20);

        var result = await Compile(text.ToString(), source);

        Assert.True(result.IsValid);
        Assert.Equal(60, source.Calls);
        Assert.InRange(source.MostAtOnce, 2, 8);
    }

    [Fact]
    public async Task A_document_without_layers_gives_an_empty_snapshot()
    {
        var result = await Compile("version: 1\n", Source());

        Assert.True(result.IsValid);
        Assert.Empty(result.Snapshot.Layers);
        Assert.Equal(3, result.Snapshot.Revision);
    }

    [Fact]
    public async Task A_coordinate_system_that_is_not_offered_is_a_warning_and_is_left_out_of_the_snapshot()
    {
        var text = "version: 1\nserver:\n  crs: [\"EPSG:4326\", \"EPSG:3857\", \"EPSG:5254\"]\n";

        var result = await Compile(text, Source());

        Assert.True(result.IsValid);
        Assert.Equal(["EPSG:4326", "EPSG:3857"], result.Snapshot.Server.Crs);
        // Offered anyway: a name in the document neither repeats a system nor changes the default.
        Assert.Equal(["EPSG:3857", "EPSG:4326", "CRS:84"], result.Snapshot.PublishedCrs.Select(crs => crs.Id));
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(("server.crs[2]", 3, 35), (warning.Path, warning.Line, warning.Column));
        Assert.StartsWith("server.crs: EPSG:5254 is not offered. ", warning.Message, StringComparison.Ordinal);
        Assert.All(["EPSG:3857", "EPSG:4326", "CRS:84"], id =>
            Assert.Contains(id, warning.Message, StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task The_example_loads_when_the_projection_knows_no_other_system()
    {
        var result = await Compile(Example.Text, FakeSource.ForExample());

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        Assert.Empty(result.Snapshot.Server.Crs);
        Assert.Equal(2, result.Warnings.Length);
    }

    [Fact]
    public async Task Errors_of_columns_sources_and_coordinate_systems_come_together_sorted()
    {
        var source = Source();
        var text =
            "version: 1\nserver: { crs: [\"EPSG:1\"] }\nsources:\n  c: { type: postgis, connection: env:A }\nlayers:\n"
            + Layer("a", "t", "    filter: { nope: 1 }\n")
            + Layer("b", "missing")
            + Layer("c", "t", "    key: other\n");
        source.Behaviour = (layer, _) =>
            layer.Table == "missing"
                ? throw new MapvoltException(ErrorKind.InvalidParameter, "Table missing does not exist.")
                : ValueTask.FromResult(FakeSource.Facts([new AttributeColumn("class", AttributeType.Text)]));

        var result = await Compile(text, source);

        Assert.Equal(["layers.a.filter.nope", "layers.b", "layers.c.key"], result.Errors.Select(e => e.Path));
        Assert.Equal(["server.crs[0]"], result.Warnings.Select(e => e.Path));
        Assert.Equal(result.Errors.OrderBy(e => e.Line).ThenBy(e => e.Column).ToArray(), result.Errors.ToArray());
    }

    // ---- compile results ----

    [Fact]
    public async Task Facts_of_the_source_are_kept_and_the_document_decides_the_rest()
    {
        var facts = FakeSource.Facts(
            [new AttributeColumn("class", AttributeType.Text)],
            GeometryKind.Line,
            overlap: false
        ) with
        {
            EstimatedRows = 42,
            Key = ["class"],
            Warnings = ["x"],
        };
        var source = new FakeSource { Behaviour = (_, _) => ValueTask.FromResult(facts) };

        var result = await Compile(Head + Layer("a", "t", "    title: T\n"), source);

        var layer = result.Snapshot!.Layers["a"];
        Assert.Equal(facts, layer.Facts);
        Assert.Equal("T", layer.Definition.Title);
        Assert.Same(result.Snapshot.Server, result.Snapshot.Server);
    }

    [Fact]
    public async Task More_than_32_conditions_give_a_warning_and_no_error()
    {
        var rules = new StringBuilder("    styles:\n      default:\n        rules:\n");
        for (var i = 0; i < 33; i++)
        {
            rules.Append($"          - when: {{ class: v{i} }}\n            fill: \"#ffffff\"\n");
        }

        var result = await Compile(Head + Layer("a", "t", rules.ToString()), Source());

        Assert.True(result.IsValid);
        var layer = result.Snapshot.Layers["a"];
        Assert.Equal(33, layer.Conditions.Length);
        Assert.Contains("33 different conditions", Assert.Single(layer.Facts.Warnings));
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(("layers.a", layer.Facts.Warnings[0]), (warning.Path, warning.Message));
    }

    [Fact]
    public async Task Exactly_32_conditions_give_no_warning()
    {
        var rules = new StringBuilder("    styles:\n      default:\n        rules:\n");
        for (var i = 0; i < 32; i++)
        {
            rules.Append($"          - when: {{ class: v{i} }}\n            fill: \"#ffffff\"\n");
        }

        var result = await Compile(Head + Layer("a", "t", rules.ToString()), Source());

        Assert.Empty(result.Snapshot!.Layers["a"].Facts.Warnings);
    }

    // ---- default style ----

    [Theory]
    [InlineData(GeometryKind.Polygon, true, 1f, false)]
    [InlineData(GeometryKind.Line, false, 1.5f, false)]
    [InlineData(GeometryKind.Point, false, null, true)]
    public async Task A_layer_without_styles_gets_one_rule_that_fits_its_kind(
        GeometryKind kind,
        bool fill,
        float? lineWidth,
        bool symbol
    )
    {
        var source = Source();
        source.Kind = kind;

        var result = await Compile(Head + Layer("a", "t"), source);

        var style = Assert.Single(result.Snapshot!.Layers["a"].Styles);
        Assert.Equal(("default", 1f), (style.Name, style.Opacity));
        var rule = Assert.Single(style.Rules);
        Assert.Equal(-1, rule.Condition);
        Assert.Equal(0, rule.FromScale);
        Assert.True(double.IsPositiveInfinity(rule.ToScale));
        Assert.Equal(fill, rule.Fill is not null);
        Assert.Equal(lineWidth, rule.Line?.Width);
        Assert.Equal(symbol, rule.Symbol is not null);
        if (symbol)
        {
            Assert.Equal((SymbolShape.Circle, 6f), (rule.Symbol!.Shape, rule.Symbol.Size));
        }

        if (fill)
        {
            Assert.Equal(255, rule.Fill!.Value.A); // opaque, so that the seams between neighbours close
            Assert.NotEqual(rule.Fill, rule.Line!.Color); // lighter than the outline
        }
    }

    [Fact]
    public async Task A_layer_of_unknown_or_mixed_kind_gets_all_three()
    {
        var result = await Compile(Head + Layer("a", "t"), Source());

        var rule = result.Snapshot!.Layers["a"].Styles[0].Rules[0];
        Assert.NotNull(rule.Fill);
        Assert.Equal(1.5f, rule.Line!.Width);
        Assert.NotNull(rule.Symbol);
    }

    [Fact]
    public async Task The_colour_of_a_layer_comes_from_a_list_of_12_by_a_stable_hash_of_its_name()
    {
        var names = Enumerable
            .Range(0, 500)
            .Select(i => $"layer_{i}")
            .Append("parcels")
            .Append("roads")
            .Append("stops")
            .ToArray();
        var text = new StringBuilder(Head);
        foreach (var name in names)
        {
            text.Append(Layer(name, "t"));
        }

        var source = Source();
        source.Kind = GeometryKind.Line;
        var first = await Compile(text.ToString(), source);
        var second = await Compile(text.ToString(), source);

        var colours = names.Select(n => first.Snapshot!.Layers[n].Styles[0].Rules[0].Line!.Color).ToArray();
        Assert.Equal(12, colours.Distinct().Count());
        Assert.All(colours, c => Assert.Equal(255, c.A));
        Assert.Equal(colours, names.Select(n => second.Snapshot!.Layers[n].Styles[0].Rules[0].Line!.Color));
        // Fixed value of a layer on its own: it must not change between versions or runs, or a restart would repaint every map.
        Assert.Equal(new Rgba(0x3f, 0x9b, 0x5a, 255), (await DefaultColours(["parcels"]))[0]);
    }

    private static async Task<Rgba[]> DefaultColours(string[] names, string stylesOf = "")
    {
        var text = new StringBuilder(Head);
        foreach (var name in names)
        {
            var own =
                name == stylesOf
                    ? "    styles:\n      s:\n        rules:\n          - stroke: { color: \"#010203\" }\n"
                    : "";
            text.Append(Layer(name, "t", own));
        }

        var source = Source();
        source.Kind = GeometryKind.Line;
        var result = await Compile(text.ToString(), source);
        return names.Select(n => result.Snapshot!.Layers[n].Styles[0].Rules[0].Line!.Color).ToArray();
    }

    [Fact]
    public async Task Two_layers_whose_names_hash_to_the_same_colour_get_two_colours()
    {
        // "landuse" and "buildings" both start at the same place of the list.
        var colours = await DefaultColours(["landuse", "buildings"]);

        Assert.NotEqual(colours[0], colours[1]);
    }

    [Fact]
    public async Task The_colour_that_is_taken_is_the_next_free_one_and_follows_the_order_of_the_document()
    {
        var forward = await DefaultColours(["landuse", "buildings"]);
        var backward = await DefaultColours(["buildings", "landuse"]);

        // The first layer keeps the colour of its name, the second takes the next one.
        Assert.Equal(forward[0], backward[0]);
        Assert.NotEqual(forward[0], forward[1]);
        Assert.NotEqual(backward[0], backward[1]);
    }

    /// <summary>Fixed values. By their hash, the first three names have place 7 of 12, the others 12, 12 and 1.</summary>
    [Fact]
    public async Task A_layer_whose_colour_is_taken_gets_the_next_one_forward_and_after_the_last_the_first()
    {
        var middle = await DefaultColours(["landuse", "buildings", "trees"]);
        var end = await DefaultColours(["water", "fields", "roads"]);

        Assert.Equal([new(0xd0, 0x6a, 0x9c, 255), new(0x6b, 0x7a, 0x8f, 255), new(0xa8, 0xa6, 0x2f, 255)], middle);
        Assert.Equal([new(0x4f, 0x5d, 0x9c, 255), new(0x3b, 0x6f, 0xb6, 255), new(0xd9, 0x82, 0x2b, 255)], end);
    }

    [Fact]
    public async Task Twelve_layers_without_styles_get_twelve_colours_and_the_thirteenth_repeats_one()
    {
        var names = Enumerable.Range(0, 13).Select(i => $"layer{i}").ToArray();

        var twelve = await DefaultColours(names[..12]);
        var thirteen = await DefaultColours(names);

        Assert.Equal(12, twelve.Distinct().Count());
        Assert.Equal(twelve, thirteen[..12]);
        Assert.Contains(thirteen[12], twelve);
    }

    [Fact]
    public async Task A_layer_with_styles_takes_no_colour()
    {
        var plain = await DefaultColours(["landuse", "buildings"]);
        var between = await DefaultColours(["landuse", "own", "buildings"], stylesOf: "own");

        Assert.Equal(plain[0], between[0]);
        Assert.Equal(plain[1], between[2]);
    }

    [Fact]
    public async Task The_example_with_the_default_styles_removed_still_compiles()
    {
        var text =
            "version: 1\nsources:\n  c: { type: postgis, connection: env:A }\nlayers:\n"
            + Layer("a", "t")
            + Layer("b", "t");

        var result = await Compile(text, Source());

        Assert.True(result.IsValid);
        Assert.Equal(["a", "b"], result.Snapshot.Layers.Keys.Order());
        Assert.NotEqual(ImmutableArray<CompiledStyle>.Empty, result.Snapshot.Layers["a"].Styles);
    }
}
