using System.Collections.Immutable;
using Mapvolt.Core;
using static Mapvolt.Config.Tests.ActiveDocument;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>The snapshot of an accepted document: the same as ever without an outage, and what it shows during one.</summary>
public sealed class ActiveDocumentSnapshotTests
{
    [Fact]
    public async Task When_every_source_answers_the_snapshot_and_the_warnings_are_those_of_a_new_document()
    {
        var text =
            "server: { crs: [\"EPSG:3857\", \"EPSG:5254\"] }\n"
            + Head
            + Layer("lakes", body: ManyConditions)
            + Layer("fields", "land");
        var expected = await new SilentSourceWorld().Compile(text, running: null, revision: 7);

        var result = await new SilentSourceWorld().CompileActive(text, known: null);

        Assert.Equal(Dump(expected.Snapshot), Dump(result.Snapshot));
        Assert.Equal(expected.Warnings, result.Warnings);
        Assert.Equal(2, result.Warnings.Length);
        Assert.Empty(result.Unchecked);
    }

    // 33 conditions are one too many for an overview, which adds a warning to the facts of the layer.
    private static readonly string ManyConditions =
        "    styles:\n      default:\n        rules:\n"
        + string.Concat(
            Enumerable.Range(0, 33).Select(i => $"          - {{ when: {{ class: v{i} }}, fill: \"#ffffff\" }}\n")
        );

    [Fact]
    public async Task Facts_that_go_from_one_snapshot_to_the_next_collect_nothing()
    {
        var text = Head + Layer("lakes", body: ManyConditions) + Layer("fields", "land");
        var first = await new SilentSourceWorld().CompileActive(text, known: null);
        var last = first;
        for (var round = 0; round < 3; round++)
        {
            var known = last.Snapshot.InOrder.ToDictionary(l => l.Definition.Name, l => l.Facts);
            var ask = new HashSet<string> { "lakes" };
            last = await Without(ErrorKind.SourceUnavailable, "city")
                .CompileActive(text, known, round == 1 ? null : ask);
        }

        Assert.Equal(Dump(first.Snapshot), Dump(last.Snapshot));
    }

    // ---- what an unavailable layer still shows ----

    [Theory]
    [InlineData("source down")]
    [InlineData("refused")]
    [InlineData("not asked")]
    public async Task An_outage_changes_no_default_colour(string outage)
    {
        // More layers than colours, every kind of geometry, and two layers that take no colour.
        GeometryKind?[] kinds = [GeometryKind.Polygon, GeometryKind.Line, GeometryKind.Point, null];
        LayerFacts Of(LayerDefinition l) => Facts(RowsNow) with { OnlyKind = kinds[int.Parse(l.Name[1..]) % 4] };
        var text = Head;
        for (var i = 0; i < 30; i++)
        {
            text += Layer($"l{i}", i % 3 == 0 ? "land" : "city", i is 4 or 9 ? Filled("#010203") : "");
        }

        var layers = Parse(text).Layers;
        var normal = await new SilentSourceWorld { Answer = Of }.Compile(text, running: null);
        var world = new SilentSourceWorld
        {
            Silence = l => outage == "source down" && l.Source == "city" ? ErrorKind.SourceUnavailable : null,
            Answer = l => outage == "refused" && l.Source == "city" ? throw Refusal(l) : Of(l),
        };
        var known = layers.Where((_, i) => i % 5 == 0).ToDictionary(l => l.Name, Of);
        var ask = layers.Where(l => outage != "not asked" || l.Source == "land").Select(l => l.Name).ToHashSet();

        var result = await world.CompileActive(text, known, ask);

        Assert.NotEmpty(result.Snapshot.Unavailable);
        Assert.All(result.Snapshot.InOrder, l =>
            Assert.Equal(Dump(normal.Snapshot!.Layers[l.Definition.Name].Styles), Dump(l.Styles))
        );
        Assert.All(result.Snapshot.Unavailable, l =>
            Assert.Equal(Colour(normal.Snapshot!.Layers[l.Definition.Name].Styles), Colour(l.Styles))
        );
    }

    private static Rgba? Colour(ImmutableArray<CompiledStyle> styles)
    {
        var rule = styles[0].Rules[0];
        return rule.Symbol?.Fill ?? rule.Line?.Color ?? rule.Fill;
    }

    [Fact]
    public async Task An_unavailable_layer_has_the_names_and_scale_ranges_of_its_styles()
    {
        const string rules =
            "{ when: { gone: x }, scale: { from: 500, to: 10000 }, fill: \"#ffffff\" }, { scale: { to: 50000 }, fill: \"#000000\" }";
        const string body =
            $"    styles:\n      day: {{ rules: [{rules}] }}\n      night: {{ rules: [{{ fill: \"#000000\" }}] }}\n";
        var world = new SilentSourceWorld { Silence = l => l.Name == "lakes" ? null : ErrorKind.Busy };

        var result = await world.CompileActive(Head + Layer("lakes", body: body) + Layer("plain"), known: null);

        var ranges =
            from layer in result.Snapshot.Unavailable
            from style in layer.Styles
            from rule in style.Rules
            select (style.Name, rule.FromScale, rule.ToScale);
        Assert.Equal([("day", 500, 10000), ("day", 0, 50000), ("night", 0, 1 / 0.0), ("default", 0, 1 / 0.0)], ranges);
    }

    // Longitude and latitude, then EPSG:3857 from the formula of EPSG method 1024, computed outside this project, then
    // EPSG:4326 and CRS:84, which are east first inside the server.
    private const string Degrees = "10.000 50.000 11.000 51.000";
    private const string Here = $"{Degrees}, 1113194.908 6446275.841 1224514.399 6621293.723, {Degrees}, {Degrees}";
    private const string InDocument = "    srid: 4326\n    extent: [10, 50, 11, 51]\n";
    private const string Elsewhere = "    srid: 4326\n    extent: [20, 50, 21, 51]\n";

    /// <summary>The known facts win, then those of a table that does not fit any more, then the document.</summary>
    [Theory]
    [InlineData("here", "elsewhere", Elsewhere, Here)]
    [InlineData("here", "refused", "", Here)]
    [InlineData("nothing", "here", Elsewhere, Here)]
    [InlineData("nothing", "refused", InDocument, Here)]
    [InlineData("nothing", "refused", "    srid: 4326\n", "not known")]
    [InlineData("nothing", "refused", "    extent: [10, 50, 11, 51]\n", "not known")] // in which coordinate system?
    [InlineData("nothing", "refused", "    srid: 5254\n    extent: [10, 50, 11, 51]\n", "not known")] // the projection throws
    [InlineData("no extent", "refused", "", "not known")] // and not the whole world
    [InlineData("nothing", "no extent", "", "not known")]
    public async Task The_extent_of_an_unavailable_layer(string known, string answer, string body, string expected)
    {
        static LayerFacts At(string place) =>
            OtherColumns with
            {
                Crs = FakeProjection.Wgs84,
                Extent = place switch
                {
                    "here" => new Box(10, 50, 11, 51),
                    "elsewhere" => new Box(20, 50, 21, 51),
                    _ => null,
                },
            };
        var facts = new Dictionary<string, LayerFacts>();
        if (known != "nothing")
        {
            facts["lakes"] = At(known) with { Columns = Facts(RowsBefore).Columns };
        }

        var world = new SilentSourceWorld { Answer = l => answer == "refused" ? throw Refusal(l) : At(answer) };

        var result = await world.CompileActive(Head + Layer("lakes", body: body + NeedsClass), facts);

        static string Text(Box b) => FormattableString.Invariant($"{b.MinX:F3} {b.MinY:F3} {b.MaxX:F3} {b.MaxY:F3}");
        var extent = Assert.Single(result.Snapshot.Unavailable).Extent;
        Assert.Equal(
            expected,
            extent is null
                ? "not known"
                : string.Join(", ", extent.Published.Select(p => p.Box).Prepend(extent.Geographic).Select(Text))
        );
    }
}
