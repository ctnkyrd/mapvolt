using System.Text.RegularExpressions;
using Mapvolt.Core;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>What "the same definition" of a layer and of a source means while the source is silent.</summary>
public sealed partial class SilentSourceDefinitionTests
{
    // ---- each key once ----

    /// <summary>
    /// The keys of a layer that the inspection of a table reads, each with two values. Null: the key is not there.
    /// </summary>
    private static readonly (string Key, string? Before, string? After)[] LayerChanges =
    [
        ("source", "city", "land"),
        ("table", "t.lakes", "t.lakes_new"),
        ("geometry", "geom", "shape"),
        ("geometry", null, "geom"),
        ("srid", "3857", "4326"),
        ("srid", null, "3857"),
        ("key", "id", "lanes"),
        ("key", "[id, lanes]", "[lanes, id]"),
        ("key", null, "id"),
        ("filter", "{ class: lake }", "{ class: pond }"),
        ("filter", "{ class: \"5\" }", "{ lanes: 5 }"),
        ("filter", "{ lanes: { gt: 5 } }", "{ lanes: { gte: 5 } }"),
        ("filter", "{ class: lake }", null),
        ("extent", "[0, 0, 10, 10]", "[0, 0, 10, 10.5]"),
        ("extent", null, "[0, 0, 10, 10]"),
        ("properties", "[id]", "[id, class]"),
        ("properties", null, "[]"),
    ];

    /// <summary>The keys that it does not read, and what the result has to hold afterwards.</summary>
    private static readonly (string Key, string? Before, string? After, string Result)[] HarmlessChanges =
    [
        ("title", "Lakes", "Göller", "Göller"),
        ("title", null, "Göller", "Göller"),
        ("title", "Göller", null, "lakes"),
        ("abstract", "All lakes", "All lakes and ponds", "All lakes and ponds"),
        ("abstract", null, "All lakes", "All lakes"),
        ("services", "[wms]", "[wfs]", "Wfs"),
        ("services", null, "[wms]", "Wms"),
        ("refresh", "2h", "3h", "03:00:00"),
        ("refresh", null, "2h", "02:00:00"),
        ("refresh", "2h", null, "never"),
        ("overview", "{ finest: 10 }", "{ finest: 11 }", "Fixed 11"),
        ("overview", null, "off", "Off "),
        ("overview", "off", "auto", "Auto "),
    ];

    private static string ValueOf(LayerDefinition layer, string key) =>
        key switch
        {
            "title" => layer.Title,
            "abstract" => layer.Abstract,
            "services" => $"{layer.Services}",
            "refresh" => layer.Refresh?.ToString("c") ?? "never",
            "overview" => $"{layer.Overview} {layer.FinestLevel}",
            _ => throw new ArgumentOutOfRangeException(nameof(key)),
        };

    private static readonly (string Key, string? Before, string? After)[] SourceChanges =
    [
        ("connection", "env:CITY_DB", "env:OTHER_DB"),
        ("transfer", "twkb", "wkb"),
        ("transfer", null, "wkb"),
        ("random_page_cost", "2", "3"),
        ("random_page_cost", null, "4"),
    ];

    public static TheoryData<string, string?, string?> LayerKeys() => Rows(LayerChanges);

    public static TheoryData<string, string?, string?> SourceKeys() => Rows(SourceChanges);

    public static TheoryData<string, string?, string?, string> HarmlessKeys()
    {
        var rows = new TheoryData<string, string?, string?, string>();
        foreach (var (key, before, after, result) in HarmlessChanges)
        {
            rows.Add(key, before, after, result);
        }

        return rows;
    }

    private static TheoryData<string, string?, string?> Rows((string Key, string? Before, string? After)[] changes)
    {
        var rows = new TheoryData<string, string?, string?>();
        foreach (var (key, before, after) in changes)
        {
            rows.Add(key, before, after);
        }

        return rows;
    }

    private static string WithLayerKey(string key, string? value)
    {
        var keys = new Dictionary<string, string?>
        {
            ["source"] = "city",
            ["table"] = "t.lakes",
            [key] = value,
        };
        return Head
            + "  lakes:\n"
            + string.Concat(keys.Where(k => k.Value is not null).Select(k => $"    {k.Key}: {k.Value}\n"))
            + Layer("rivers");
    }

    private static string WithSourceKey(string key, string? value)
    {
        var keys = new Dictionary<string, string?>
        {
            ["type"] = "postgis",
            ["connection"] = "env:CITY_DB",
            [key] = value,
        };
        return "version: 1\nsources:\n  city:\n"
            + string.Concat(keys.Where(k => k.Value is not null).Select(k => $"    {k.Key}: {k.Value}\n"))
            + "  land: { type: postgis, connection: env:LAND_DB }\nlayers:\n"
            + Layer("lakes")
            + Layer("fields", "land");
    }

    [Theory]
    [MemberData(nameof(LayerKeys))]
    public async Task A_layer_with_one_changed_key_that_the_inspection_reads_is_changed(
        string key,
        string? before,
        string? after
    )
    {
        var running = await Running(WithLayerKey(key, before));
        var text = WithLayerKey(key, after);

        var same = await Silent().Compile(WithLayerKey(key, before), running);
        var answered = await new SilentSourceWorld().Compile(text, running);
        var world = Silent();
        var changed = await world.Compile(text, running);

        // The key is the only reason: without the change it is accepted, and the new value is fine in itself.
        Assert.True(same.IsValid, string.Join("\n", same.Errors));
        Assert.True(answered.IsValid, string.Join("\n", answered.Errors));
        var error = Assert.Single(changed.Errors); // and not rivers, which did not change
        Assert.Equal(("layers.lakes", 6, 3), (error.Path, error.Line, error.Column));
        Assert.Equal(world.Refused("lakes"), error.Message);

        static SilentSourceWorld Silent() => Without(ErrorKind.SourceUnavailable, "city", "land");
    }

    [Theory]
    [MemberData(nameof(HarmlessKeys))]
    public async Task A_key_that_the_inspection_does_not_read_is_accepted_with_its_new_value(
        string key,
        string? before,
        string? after,
        string value
    )
    {
        var running = await Running(WithLayerKey(key, before));
        Assert.NotEqual(value, ValueOf(running.Snapshot.Layers["lakes"].Definition, key));
        var world = Without(ErrorKind.SourceUnavailable, "city");

        var result = await world.Compile(WithLayerKey(key, after), running);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        var layer = result.Snapshot.Layers["lakes"];
        Assert.Equal(value, ValueOf(layer.Definition, key));
        Assert.Equal(RowsBefore, layer.Facts.EstimatedRows);
        Assert.Equal(world.Kept("city", 2), Assert.Single(result.Warnings).Message);
    }

    [Fact]
    public async Task A_harmless_change_does_not_hide_one_that_the_inspection_reads()
    {
        var running = await Running(Head + Layer("lakes"));
        var text = Head + Layer("lakes", body: "    title: Göller\n    overview: off\n    srid: 3857\n");
        var world = Without(ErrorKind.SourceUnavailable, "city");

        var result = await world.Compile(text, running);

        Assert.Equal(world.Refused("lakes"), Assert.Single(result.Errors).Message);
    }

    [Theory]
    [MemberData(nameof(SourceKeys))]
    public async Task Every_layer_of_a_silent_source_with_one_changed_key_is_changed(
        string key,
        string? before,
        string? after
    )
    {
        var running = await Running(WithSourceKey(key, before));
        var text = WithSourceKey(key, after);

        var same = await Silent().Compile(WithSourceKey(key, before), running);
        var answered = await new SilentSourceWorld().Compile(text, running);
        var world = Silent();
        var changed = await world.Compile(text, running);

        Assert.True(same.IsValid, string.Join("\n", same.Errors));
        Assert.True(answered.IsValid, string.Join("\n", answered.Errors));
        Assert.Equal(world.Refused("lakes"), Assert.Single(changed.Errors).Message); // and not fields, on land
        Assert.Equal(["city", "land"], changed.SilentSources);

        static SilentSourceWorld Silent() => Without(ErrorKind.SourceUnavailable, "city", "land");
    }

    /// <summary>
    /// The lists above are complete. The reader of the document says which keys there are, so a key that is added to
    /// the document later makes this test fail until somebody decides whether the inspection of a table reads it.
    /// </summary>
    [Fact]
    public void Each_key_of_a_layer_and_a_source_is_changed_once_and_is_either_read_by_the_inspection_or_not()
    {
        const string unknown = "zzzzqqqqzzzz";
        var ofLayers = AllowedKeys(Head + Layer("lakes", body: $"    {unknown}: 1\n"), unknown);
        var ofSources = AllowedKeys(WithSourceKey(unknown, "1"), unknown);

        // Both groups one after the other: a key that is in both would be there twice. Styles have their own tests, and
        // the type has one possible value. Access needs clients, so SilentSourceReviewTests and AccessDocumentTests
        // change it while the source is silent.
        Assert.Equal(
            ofLayers.Except(["styles", "access"]).Order(),
            LayerChanges.Select(c => c.Key).Distinct().Concat(HarmlessChanges.Select(c => c.Key).Distinct()).Order()
        );
        Assert.Equal(ofSources.Except(["type"]).Order(), SourceChanges.Select(c => c.Key).Distinct().Order());
    }

    private static string[] AllowedKeys(string text, string unknown)
    {
        var error = Assert.Single(ConfigurationDocument.Parse(text).Errors);
        Assert.Contains($"unknown key \"{unknown}\"", error.Message);
        var match = Allowed().Match(error.Message);
        Assert.True(match.Success, $"the error does not list the keys: {error.Message}");
        return match.Groups[1].Value.Split(", ");
    }

    [GeneratedRegex(@"Allowed keys: ([a-z_, ]+)\.")]
    private static partial Regex Allowed();

    // ---- another writing, the same meaning ----

    private const string OneWriting = """
        version: 1
        sources:
          city: { type: postgis, connection: env:CITY_DB }
          land: { type: postgis, connection: env:LAND_DB, random_page_cost: 4 }
        layers:
          lakes:
            title: Göller
            source: city
            table: t.lakes
            key: id
            filter: { class: [lake, pond], lanes: { gte: 1, lt: 5 } }
            extent: [0, 0, 1000, 500.5]
            services: [wms, wfs]
            properties: [id, class]
            refresh: 2h
            styles:
              default: { rules: [{ fill: "#112233" }] }
          rivers:
            source: city
            table: t.rivers
        """;

    private const string OtherWriting = """
        # the same, by somebody else
        version: 1
        layers:
          "lakes":
            styles:
              default:
                rules:
                  - fill: '#112233'
            refresh: 120m
            properties:
              - id
              - "class"
            services: [wfs, wms]
            extent: [0.0, 0, 1e3, 500.50]
            filter:
              lanes: { lt: 5, gte: 1 }
              class: [pond, lake]
            key: [id]
            table: "t.lakes"
            source: 'city'
            title: "Göller"
          rivers:
            overview: auto
            services: [wms, wfs]
            title: rivers
            table: t.rivers
            source: city
        sources:
          land: { random_page_cost: 4.0, connection: "env:LAND_DB", type: postgis }
          city:
            random_page_cost: 1.10
            transfer: twkb
            connection: "env:CITY_DB"
            type: postgis
        """;

    [Theory]
    [InlineData("#112233")]
    [InlineData("#445566")] // with a new colour too: the digest of the whole document is not what counts
    public async Task A_document_that_says_the_same_in_another_way_changes_no_layer(string colour)
    {
        var running = await Running(OneWriting);
        Assert.Equal(running.Document.Digest, Parse(OtherWriting).Digest);
        var text = OtherWriting.Replace("#112233", colour, StringComparison.Ordinal);

        var result = await Without(ErrorKind.SourceUnavailable, "city").Compile(text, running);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        Assert.Equal(["city"], result.SilentSources);
        Assert.Equal(["lakes", "rivers"], result.Snapshot!.InOrder.Select(l => l.Definition.Name));
        Assert.All(result.Snapshot.InOrder, l => Assert.Equal(RowsBefore, l.Facts.EstimatedRows));
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(LineOf(text, "  city:"), warning.Line);
    }

    // ---- what is not part of the definition ----

    [Fact]
    public async Task Settings_order_and_other_layers_do_not_change_a_layer()
    {
        var running = await Running(Head + Layer("lakes") + Layer("rivers") + Layer("old"));
        var text =
            "version: 1\nserver: { title: Another title }\nlimits: { live_rows: 5000 }\nsources:\n"
            + "  more: { type: postgis, connection: env:MORE_DB }\n"
            + "  city: { type: postgis, connection: env:CITY_DB }\nlayers:\n"
            + Layer("rivers")
            + Layer("woods", "more")
            + Layer("lakes");
        var world = Without(ErrorKind.SourceUnavailable, "city");

        var result = await world.Compile(text, running);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        Assert.Equal(["rivers", "woods", "lakes"], result.Snapshot!.InOrder.Select(l => l.Definition.Name));
        Assert.Equal("Another title", result.Snapshot.Server.Title);
        Assert.Equal(world.Kept("city", 2), Assert.Single(result.Warnings).Message);
    }

    [Fact]
    public async Task The_columns_of_a_new_style_are_checked_against_the_old_facts()
    {
        var running = await Running(Head + Layer("lakes", body: Filled("#112233")));

        var known = await Compile("{ class: lake }");
        var unknown = await Compile("{ clas: lake }");
        var mismatch = await Compile("{ lanes: many }");

        Assert.True(known.IsValid, string.Join("\n", known.Errors));
        Assert.Equal("layers.lakes.styles.default.rules[0].when.clas", Assert.Single(unknown.Errors).Path);
        Assert.Contains(
            "no column \"clas\" that the server may read. Did you mean \"class\"?",
            unknown.Errors[0].Message
        );
        Assert.Contains("does not fit column \"lanes\"", Assert.Single(mismatch.Errors).Message);
        Assert.All([known, unknown, mismatch], r => Assert.Equal(["city"], r.SilentSources));

        Task<CompileResult> Compile(string when) =>
            Without(ErrorKind.SourceUnavailable, "city")
                .Compile(Head + Layer("lakes", body: Filled("#112233", when)), running);
    }
}
