using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

public sealed class DigestTests
{
    private static string DigestOf(string text)
    {
        var result = ConfigurationDocument.Parse(text);
        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        return result.Document.Digest;
    }

    private const string Small = """
        version: 1
        server:
          title: Maps
          cors: ["https://a.org"]
        sources:
          city: { type: postgis, connection: "env:CITY_DB" }
        layers:
          roads:
            source: city
            table: osm.roads
            properties: [a, b]
            styles:
              default:
                rules:
                  - when: { class: motorway, lanes: 2 }
                    stroke: { color: "#f0a050", width: 5 }
                  - stroke: { color: "#ffffff", width: 2 }
              other:
                rules:
                  - stroke: { color: "#000000", width: 1 }
          stops:
            source: city
            table: transit.stops
        """;

    [Fact]
    public void The_digest_is_a_hash_of_64_hex_characters_and_stable()
    {
        var digest = DigestOf(Small);

        Assert.Matches("^[0-9a-f]{64}$", digest);
        Assert.Equal(digest, DigestOf(Small));
        Assert.Equal(digest, DigestOf(Small.Replace("\n", "\r\n")));
    }

    [Fact]
    public void Comments_spacing_quotes_and_flow_or_block_style_do_not_change_it()
    {
        var other = """
            # a comment
            version:   1
            server:
              cors:
                - 'https://a.org'    # quoted differently
              title: "Maps"
            sources:
              city:
                connection: env:CITY_DB
                type: postgis


            layers:
              roads:
                table: osm.roads
                source: city
                properties:
                  - a
                  - b
                styles:
                  default:
                    rules:
                      - when:
                          lanes: 2
                          class: motorway
                        stroke:
                          width: 5.0
                          color: "#F0A050"
                      - stroke: { width: 2, color: "#ffffff" }
                  other:
                    rules: [{ stroke: { color: "#000000", width: 1 } }]
              stops: { table: transit.stops, source: city }
            """;

        Assert.Equal(DigestOf(Small), DigestOf(other));
    }

    [Fact]
    public void The_order_of_sources_styles_and_keys_does_not_change_it_but_the_order_of_layers_does()
    {
        var reordered = """
            layers:
              roads:
                styles:
                  other:
                    rules:
                      - stroke: { color: "#000000", width: 1 }
                  default:
                    rules:
                      - when: { class: motorway, lanes: 2 }
                        stroke: { color: "#f0a050", width: 5 }
                      - stroke: { color: "#ffffff", width: 2 }
                properties: [a, b]
                table: osm.roads
                source: city
              stops:
                source: city
                table: transit.stops
            sources:
              city: { connection: "env:CITY_DB", type: postgis }
            server:
              cors: ["https://a.org"]
              title: Maps
            version: 1
            """;

        Assert.Equal(DigestOf(Small), DigestOf(reordered));
    }

    [Fact]
    public void The_order_of_layers_changes_it_because_it_is_the_order_of_Capabilities()
    {
        var swapped = """
            version: 1
            server:
              title: Maps
              cors: ["https://a.org"]
            sources:
              city: { type: postgis, connection: "env:CITY_DB" }
            layers:
              stops:
                source: city
                table: transit.stops
              roads:
                source: city
                table: osm.roads
                properties: [a, b]
                styles:
                  default:
                    rules:
                      - when: { class: motorway, lanes: 2 }
                        stroke: { color: "#f0a050", width: 5 }
                      - stroke: { color: "#ffffff", width: 2 }
                  other:
                    rules:
                      - stroke: { color: "#000000", width: 1 }
            """;

        Assert.NotEqual(DigestOf(Small), DigestOf(swapped));
    }

    [Fact]
    public void A_default_that_is_written_out_has_the_digest_of_the_default()
    {
        Assert.Equal(DigestOf(Small), DigestOf(Small.Replace("  title: Maps", "  title: Maps\n  trusted_proxies: []")));
        Assert.Equal(
            DigestOf(Small),
            DigestOf(Small.Replace("sources:", "limits: { deadline: 10s, live_rows: 2000000 }\nsources:"))
        );
    }

    [Theory]
    [InlineData("title: Maps", "title: Maps2")]
    [InlineData("table: osm.roads", "table: osm.road")]
    [InlineData("properties: [a, b]", "properties: [b, a]")]
    [InlineData("cors: [\"https://a.org\"]", "cors: [\"https://b.org\"]")]
    [InlineData("width: 5 }", "width: 6 }")]
    [InlineData("when: { class: motorway, lanes: 2 }", "when: { class: motorway, lanes: \"2\" }")]
    [InlineData("when: { class: motorway, lanes: 2 }", "when: { class: motorway, lanes: 2.0 }")]
    [InlineData("connection: \"env:CITY_DB\"", "connection: \"env:OTHER_DB\"")]
    [InlineData("  stops:", "  stops2:")]
    public void A_change_of_content_changes_it(string from, string to)
    {
        Assert.NotEqual(DigestOf(Small), DigestOf(Small.Replace(from, to)));
    }

    [Fact]
    public void The_order_of_rules_changes_it()
    {
        var swapped = Small.Replace(
            "          - when: { class: motorway, lanes: 2 }\n            stroke: { color: \"#f0a050\", width: 5 }\n          - stroke: { color: \"#ffffff\", width: 2 }\n",
            "          - stroke: { color: \"#ffffff\", width: 2 }\n          - when: { class: motorway, lanes: 2 }\n            stroke: { color: \"#f0a050\", width: 5 }\n"
        );

        Assert.NotEqual(Small, swapped);
        Assert.NotEqual(DigestOf(Small), DigestOf(swapped));
    }

    [Fact]
    public void Without_a_style_called_default_the_first_style_counts()
    {
        var one =
            "version: 1\nsources: { c: { type: postgis, connection: env:A } }\nlayers:\n  a:\n    source: c\n    table: t\n    styles:\n      x: { rules: [{ fill: \"#ffffff\" }] }\n      y: { rules: [{ fill: \"#000000\" }] }\n";
        var two =
            "version: 1\nsources: { c: { type: postgis, connection: env:A } }\nlayers:\n  a:\n    source: c\n    table: t\n    styles:\n      y: { rules: [{ fill: \"#000000\" }] }\n      x: { rules: [{ fill: \"#ffffff\" }] }\n";

        Assert.NotEqual(DigestOf(one), DigestOf(two));
    }

    [Fact]
    public void Strings_that_join_to_the_same_text_still_differ()
    {
        var a = "version: 1\nserver: { title: \"ab\", cors: [\"https://c.org\"] }";
        var b = "version: 1\nserver: { title: \"a\", cors: [\"https://c.org\"] }";

        Assert.NotEqual(DigestOf(a), DigestOf(b));
    }

    // ---- the digest of what an overview depends on ----

    private static async Task<CompiledLayer> CompileRoads(
        string layerBody,
        bool? overlap = null,
        GeometryKind? kind = GeometryKind.Polygon
    )
    {
        var text =
            "version: 1\nsources: { c: { type: postgis, connection: env:A } }\nlayers:\n  roads:\n    source: c\n    table: osm.roads\n"
            + layerBody;
        var parsed = ConfigurationDocument.Parse(text);
        Assert.True(parsed.IsValid, string.Join("\n", parsed.Errors));
        var source = new FakeSource
        {
            Behaviour = (_, _) =>
                ValueTask.FromResult(
                    FakeSource.Facts(
                        [
                            new AttributeColumn("class", AttributeType.Text, []),
                            new AttributeColumn("lanes", AttributeType.Int32, []),
                            new AttributeColumn("tunnel", AttributeType.Boolean, []),
                        ],
                        kind,
                        overlap
                    )
                ),
        };
        var result = await SnapshotCompiler.CompileAsync(
            parsed.Document,
            1,
            new FakeSources(source),
            new FakeProjection(),
            TestContext.Current.CancellationToken
        );
        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        return result.Snapshot.Layers["roads"];
    }

    private const string TwoClasses =
        "    styles:\n      default:\n        rules:\n          - when: { class: a }\n            fill: \"#112233\"\n            stroke: { color: \"#445566\", width: 1 }\n          - fill: \"#778899\"\n            stroke: { color: \"#445566\", width: 1 }\n";

    [Fact]
    public async Task Colour_width_opacity_and_scale_do_not_change_the_build_digest()
    {
        var baseline = await CompileRoads(TwoClasses);

        var recoloured = await CompileRoads(TwoClasses.Replace("#112233", "#ffffff").Replace("#778899", "#000000"));
        var rescaled = await CompileRoads(
            TwoClasses.Replace("fill: \"#112233\"", "scale: { to: 5000 }\n            fill: \"#112233\"")
        );
        var faded = await CompileRoads(
            TwoClasses.Replace("      default:\n", "      default:\n        opacity: 0.5\n")
        );
        var retitled = await CompileRoads("    title: Something else\n" + TwoClasses);
        var wider = await CompileRoads(TwoClasses.Replace("width: 1 }", "width: 3 }"));

        Assert.All([recoloured, rescaled, faded, retitled, wider], layer =>
            Assert.Equal(baseline.BuildDigest, layer.BuildDigest)
        );
    }

    [Fact]
    public async Task What_the_overview_is_built_from_changes_the_build_digest()
    {
        var baseline = await CompileRoads(TwoClasses);

        var otherCondition = await CompileRoads(TwoClasses.Replace("class: a", "class: b"));
        var newCondition = await CompileRoads(
            TwoClasses.Replace(
                "          - fill: \"#778899\"",
                "          - when: { lanes: 2 }\n            fill: \"#778899\""
            )
        );
        var filtered = await CompileRoads("    filter: { tunnel: false }\n" + TwoClasses);
        var otherGeometry = await CompileRoads("    geometry: shape\n" + TwoClasses);
        var otherSrid = await CompileRoads("    srid: 5254\n" + TwoClasses);
        var noOverview = await CompileRoads("    overview: off\n" + TwoClasses);

        var digests = new[]
        {
            baseline,
            otherCondition,
            newCondition,
            filtered,
            otherGeometry,
            otherSrid,
            noOverview,
        }.Select(l => l.BuildDigest);
        Assert.Equal(7, digests.Distinct().Count());
    }

    [Fact]
    public async Task The_order_of_rules_changes_the_build_digest_unless_polygons_do_not_overlap()
    {
        var swapped = TwoClasses.Replace(
            "          - when: { class: a }\n            fill: \"#112233\"\n            stroke: { color: \"#445566\", width: 1 }\n          - fill: \"#778899\"\n            stroke: { color: \"#445566\", width: 1 }\n",
            "          - fill: \"#778899\"\n            stroke: { color: \"#445566\", width: 1 }\n          - when: { class: a }\n            fill: \"#112233\"\n            stroke: { color: \"#445566\", width: 1 }\n"
        );
        Assert.NotEqual(TwoClasses, swapped);

        var unknown = (await CompileRoads(TwoClasses), await CompileRoads(swapped));
        var overlapping = (await CompileRoads(TwoClasses, overlap: true), await CompileRoads(swapped, overlap: true));
        var separate = (await CompileRoads(TwoClasses, overlap: false), await CompileRoads(swapped, overlap: false));
        var lines = (
            await CompileRoads(TwoClasses, kind: GeometryKind.Line),
            await CompileRoads(swapped, kind: GeometryKind.Line)
        );

        Assert.NotEqual(unknown.Item1.BuildDigest, unknown.Item2.BuildDigest);
        Assert.NotEqual(overlapping.Item1.BuildDigest, overlapping.Item2.BuildDigest);
        Assert.Equal(separate.Item1.BuildDigest, separate.Item2.BuildDigest);
        Assert.Equal(lines.Item1.BuildDigest, lines.Item2.BuildDigest);
    }

    [Fact]
    public async Task Outlines_that_differ_between_classes_make_every_change_of_them_a_rebuild()
    {
        var same = await CompileRoads(TwoClasses);
        var sameRecoloured = await CompileRoads(TwoClasses.Replace("#445566", "#000000"));
        var differ = await CompileRoads(
            TwoClasses.Replace(
                "stroke: { color: \"#445566\", width: 1 }\n          - fill",
                "stroke: { color: \"#445566\", width: 2 }\n          - fill"
            )
        );
        var differRecoloured = await CompileRoads(
            TwoClasses.Replace(
                "stroke: { color: \"#445566\", width: 1 }\n          - fill",
                "stroke: { color: \"#abcdef\", width: 2 }\n          - fill"
            )
        );

        Assert.Equal(same.BuildDigest, sameRecoloured.BuildDigest);
        Assert.NotEqual(same.BuildDigest, differ.BuildDigest);
        Assert.NotEqual(differ.BuildDigest, differRecoloured.BuildDigest);
    }

    [Fact]
    public async Task The_same_conditions_written_in_another_order_give_one_condition()
    {
        var layer = await CompileRoads(
            "    styles:\n      default:\n        rules:\n          - when: { class: a, lanes: 2 }\n            fill: \"#112233\"\n          - when: { lanes: 2, class: a }\n            fill: \"#445566\"\n      other:\n        rules:\n          - when: { class: [b, a] }\n            fill: \"#112233\"\n          - when: { class: [a, b] }\n            fill: \"#112233\"\n"
        );

        Assert.Equal(2, layer.Conditions.Length);
        Assert.Equal([0, 0], layer.Styles[0].Rules.Select(r => r.Condition));
        Assert.Equal([1, 1], layer.Styles[1].Rules.Select(r => r.Condition));
    }

    [Fact]
    public void The_digest_of_the_snapshot_is_the_digest_of_the_document()
    {
        var parsed = ConfigurationDocument.Parse(Small);
        Assert.Equal(DigestOf(Small), parsed.Document!.Digest);
        Assert.Equal(ImmutableArray<ConfigurationError>.Empty, parsed.Errors);
    }
}
