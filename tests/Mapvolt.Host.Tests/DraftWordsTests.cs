using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis;
using static Mapvolt.Host.Tests.DraftWordsRig;
using static Mapvolt.Sources.PostGis.TableProblemKind;

namespace Mapvolt.Host.Tests;

/// <summary>
/// From a survey to the comments of a draft. The files in <c>drafts</c> are written by hand from the agreed texts. Every
/// text here went through the writer, and the reader of the server found exactly the layers that were meant.
/// </summary>
[Trait("Package", "Draft")]
public sealed class DraftWordsTests
{
    private static string[] Header(string text) => text[..text.IndexOf("\n\n")].Split('\n');

    [Fact]
    public void A_draft_with_layers_and_left_out_tables()
    {
        var text = Text(
            null,
            "env:CITY_DB",
            12,
            LeftOut(OtherSrid, "cadastre", "buildings"),
            Layer("cadastre", "buildings_3857") with
            {
                Facts = Facts with { Key = [], OnlyKind = null },
                SridFromRows = 3857,
                KeyCandidates = ["gid", "usage", "name"],
            },
            LeftOut(OtherSrid, "cadastre", "parcels"),
            Layer("cadastre", "İlçe Sınırı") with
            {
                Facts = Facts with { OnlyKind = GeometryKind.Polygon },
            },
            LeftOut(NoRight, "hr", "home_addresses"),
            Layer("osm", "roads") with
            {
                KeyCandidates = ["id"],
            }, // it has a key
            LeftOut(Geography, "public", "gps_tracks") with
            {
                Geometry = "path",
            },
            LeftOut(Other, "public", "old_view") with
            {
                Problem = new(
                    Other,
                    "A function or foreign table behind it failed (error 42P01): a name was not found. Mapvolt reads with "
                        + "the search path pg_catalog, so a name in a function needs its schema. If it has one, the object is "
                        + "missing. The PostgreSQL log names it."
                ),
            },
            Layer("public", "osm_roads") with
            {
                Facts = Facts with { Key = [], Extent = null },
                KeyCandidates = ["osm_id"],
            },
            Layer("transit", "stops") with
            {
                Facts = Facts with { OnlyKind = GeometryKind.Point },
                OtherGeometries = ["entrance"],
            }
        );

        Assert.Equal(Expected("city"), text);
    }

    [Fact]
    public void A_draft_that_publishes_nothing()
    {
        SurveyedTable[] tables =
        [
            LeftOut(Name, "osm", "a.b") with
            {
                RightsOnColumns = true,
                RowSecurity = true,
            },
            LeftOut(NoRight, "osm", "closed"),
            LeftOut(NoSrid, "osm", "empty"),
            LeftOut(NoRight, "osm", "half.closed") with
            {
                RightsOnColumns = true,
                Geometry = "the \"geom\"",
            },
            LeftOut(NoRight, "osm", "par\u200bcels"),
            LeftOut(Surface, "osm", "roofs"),
            LeftOut(TimedOut, "osm", "slow"),
            LeftOut(TimedOut, "osm", "slower"),
            LeftOut(Other, "osm", "view"),
        ];

        Assert.Equal(Expected("nothing"), Text("osm", "file:/run/secrets/db", 3, tables));
    }

    [Fact]
    public void The_header_counts_layers_and_tables()
    {
        string[] Of(string? schema, int without, params SurveyedTable[] tables) =>
            Header(Text(schema, "env:CITY_DB", without, tables));
        var (a, b, late) = (Layer("s", "a"), Layer("s", "b"), LeftOut(TimedOut, "s", "a\u200b"));

        Assert.Equal("# 1 layer. No table is left out.", Of(null, 0, a)[^2]);
        Assert.Equal(
            "# 2 layers. No table is left out. 1,234 tables have no geometry or geography column.",
            Of(null, 1234, a, b)[^2]
        );
        var header = Of("s", 1, a, late); // it stands under names, and was still not checked
        Assert.Equal("# NOT COMPLETE: 1 table not checked in time. See the end of this file.", header[0]);
        Assert.Equal("# Only the schema \"s\" was read.", header[^3]);
        Assert.Equal(
            "# 1 layer. 1 table is left out: see the end of this file. 1 table has no geometry or geography column.",
            header[^2]
        );
        var words = DraftWords.Of(new Survey([a, late, LeftOut(OtherSrid, "s", "c")], 0, false), null, "env:A");
        Assert.Equal(["1 in another SRID", "1 with a name that needs a look"], words.Reasons);
        Assert.Equal(1, words.NotChecked);

        const string Nothing = "# NOTHING IS PUBLISHED: this draft has no layers.";
        string[] here =
        [
            Nothing,
            "# No table or view in this database has a geometry or geography column.",
            "# Check that the connection names the right database.",
        ];
        Assert.Equal(here, Of(null, 7));
        string[] inSchema =
        [
            Nothing,
            "# No table or view in schema \"s\" has a geometry or geography column.",
            "# Check the name of the schema.",
        ];
        Assert.Equal(inSchema, Of("s", 7));
        string[] only =
        [
            "# The only table with a geometry or geography column did not become a layer:",
            "#   1 in another SRID",
        ];
        Assert.Equal(only, Of(null, 0, LeftOut(OtherSrid, "s", "a"))[1..3]);
        Assert.Contains(
            "# Run mapvolt init again when the database is less busy, into a new file, or with --schema for one schema at a time.",
            Lines(LeftOut(TimedOut, "s", "a"))
        );
    }

    [Fact]
    public void The_reasons_have_the_order_of_the_sections()
    {
        var one = Enum.GetValues<TableProblemKind>().Reverse().Select(k => LeftOut(k, "s", $"t{k}"));
        string[] expected =
        [
            "1 in another SRID",
            "1 with the type geography",
            "1 without an SRID",
            "1 that the user of the connection may not read",
            "1 with a name that needs a look",
            "1 with surfaces",
            "1 not checked in time",
            "1 for other reasons",
        ];

        Assert.Equal(expected, DraftWords.Of(new Survey([.. one], 0, false), null, "env:A").Reasons);
    }

    /// <summary>Without the quotes a copied layer would name no source: YAML reads a truth value.</summary>
    [Fact]
    public void The_source_in_the_advice_is_written_as_in_the_document()
    {
        var lines = Text(null, "env:TRUE", 0, LeftOut(NoSrid, "s", "a")).Split('\n');

        Assert.Contains("  \"true\": { type: postgis, connection: \"env:TRUE\" }", lines);
        Assert.Contains("#     source: \"true\"", lines);
    }

    /// <summary>Whoever made a view chose its code and its error, and waits for a superuser to run it.</summary>
    [Theory]
    [InlineData(
        Name,
        "Check first who owns it, and do not query it as a superuser: a view runs code of whoever made it."
    )]
    [InlineData(NoSrid, "set the SRID in the database first, as the owner of the table, then run mapvolt init again.")]
    [InlineData(
        Other,
        "Do not query such a view as a superuser to find the cause: that runs its code with all rights."
    )]
    [InlineData(Other, "Whoever made the view can have written that error, so check it before you act on it.")]
    public void A_section_about_things_of_others_warns(TableProblemKind kind, string warning) =>
        Assert.Contains(Lines(LeftOut(kind, "s", "a")), l => l.StartsWith("# ") && l.Contains(warning));
}
