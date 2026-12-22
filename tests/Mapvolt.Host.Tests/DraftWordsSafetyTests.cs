using Mapvolt.Config;
using Mapvolt.Sources.PostGis;
using static Mapvolt.Host.Tests.DraftWordsRig;
using static Mapvolt.Sources.PostGis.TableProblemKind;

namespace Mapvolt.Host.Tests;

/// <summary>
/// Which section a table stands in, and what an administrator may paste from it. Whoever can create a table chooses
/// its names, so no statement of the draft may open or run anything that he planted.
/// </summary>
[Trait("Package", "Draft")]
public sealed class DraftWordsSafetyTests
{
    private const string Hidden = "par\u200bcels";

    /// <summary>The headings in the order of the file.</summary>
    private static readonly string[] Headings =
    [
        "Another SRID",
        "Type geography",
        "No SRID",
        "No right to read",
        "Names that",
        "Surfaces",
        "Not checked",
        "Other reasons",
    ];

    private static string? HeadingOf(string line) => Headings.SingleOrDefault(h => line.StartsWith("# " + h));

    private static string[] SectionsOf(params SurveyedTable[] tables) =>
        [.. Lines(tables).Select(HeadingOf).OfType<string>()];

    private static bool IsStatement(string line) => line.Contains("GRANT ") || line.Contains("CREATE ");

    [Fact]
    public void The_sections_have_one_order_and_each_kind_has_its_own()
    {
        var kinds = Enum.GetValues<TableProblemKind>();
        Assert.Equal(Headings, SectionsOf([.. kinds.Reverse().Select(k => LeftOut(k, "s", $"t{k}"))]));

        TableProblemKind[] order = [OtherSrid, Geography, NoSrid, NoRight, Name, Surface, TimedOut, Other];
        Assert.Equal(Headings, order.Select(k => Assert.Single(SectionsOf(LeftOut(k, "s", "t")))));
    }

    /// <summary>A name with a sign that nobody sees comes before every other reason, and never stands in a statement.</summary>
    [Fact]
    public void A_hidden_name_stands_under_names_and_in_no_statement()
    {
        foreach (var kind in Enum.GetValues<TableProblemKind>())
        {
            var table = LeftOut(kind, "s", "t");
            foreach (var one in HiddenIn(table))
            {
                var lines = Lines(one);

                Assert.Equal(["Names that"], lines.Select(HeadingOf).OfType<string>());
                Assert.DoesNotContain(lines, l => IsStatement(l) && l.Contains("par"));
                var mark = kind == NoRight ? "  no right to read" : "";
                Assert.Contains($"#   {Draft.Visible(one.QuotedName)}{mark}", lines);
            }
        }

        // A readable one that a document can hold stays a layer.
        Assert.All(HiddenIn(Layer("s", "t")), t => Assert.Empty(SectionsOf(t)));
    }

    private static SurveyedTable[] HiddenIn(SurveyedTable table) =>
        [
            Named(table, Hidden, "t"),
            Named(table, "s", Hidden),
            table with
            {
                Geometry = Hidden,
            },
            table with
            {
                PostGisSchema = Hidden,
            },
        ];

    [Fact]
    public void A_name_that_a_document_cannot_hold_stands_under_names_unless_the_table_is_closed()
    {
        foreach (var name in new[] { "a.b", "\"a\"", new string('a', 64) })
        {
            Assert.Equal(["Names that"], SectionsOf(LeftOut(Name, "s", name)));
            Assert.Equal(["Names that"], SectionsOf(LeftOut(OtherSrid, "s", name)));
            Assert.Equal(["Names that"], SectionsOf(Layer("s", name))); // the survey let it pass

            var closed = LeftOut(NoRight, "s", name);
            Assert.Equal(["No right to read"], SectionsOf(closed));
            Assert.Contains($"#   GRANT SELECT ON {closed.QuotedName} TO <user>;", Lines(closed));
        }
    }

    [Fact]
    public void SRIDs_ascend_and_marks_are_explained_where_they_stand()
    {
        var plain = LeftOut(OtherSrid, "s", "a", 32635);
        var column = LeftOut(OtherSrid, "s", "b", 5254) with { RightsOnColumns = true };
        var both = LeftOut(OtherSrid, "s", "c", 32635) with { RightsOnColumns = true, RowSecurity = true };
        var rows = LeftOut(Geography, "s", "d") with { RowSecurity = true };
        const string Marks =
            "# Marks: \"rights on single columns\" means that <user> may not read the whole table. "
            + "\"row level security\" means that rows may be hidden from <user>.";
        string[] lists =
        [
            "",
            "# SRID 5254: 1 table",
            "#   \"s\".\"b\"  geometry \"geom\"  rights on single columns",
            "",
            "# SRID 32635: 2 tables",
            "#   \"s\".\"a\"  geometry \"geom\"",
            "#   \"s\".\"c\"  geometry \"geom\"  rights on single columns, row level security",
            "",
        ];

        var lines = Lines(plain, column, both, rows);

        var at = Array.IndexOf(lines, Marks);
        Assert.Equal(lists, lines[(at + 1)..(at + 1 + lists.Length)]);
        string[] geography = [Marks, "# Tables:", "#   \"s\".\"d\"  geography \"geom\"  row level security", ""];
        Assert.Equal(geography, lines[^4..]);
        Assert.Equal(2, lines.Count(l => l == Marks));
        Assert.DoesNotContain(Marks, Lines(plain, LeftOut(Geography, "s", "e")));
    }

    /// <summary>Each recipe names the schema of PostGIS of the tables below it. The expected text is that of the file.</summary>
    [Fact]
    public void Two_schemas_of_PostGIS_have_a_recipe_each()
    {
        SurveyedTable[] In(string postgis) =>
            [
                LeftOut(OtherSrid, "cadastre", "buildings") with
                {
                    PostGisSchema = postgis,
                },
                LeftOut(OtherSrid, "cadastre", "parcels") with
                {
                    PostGisSchema = postgis,
                },
                LeftOut(Geography, "public", "gps_tracks") with
                {
                    PostGisSchema = postgis,
                    Geometry = "path",
                },
            ];
        var city = Expected("city");
        var (srid, geography, end) = (
            city.IndexOf("# Another SRID"),
            city.IndexOf("# Type geography"),
            city.IndexOf("# No right to read")
        );
        string For(int from, int to, string postgis) =>
            city[from..to].Replace("\"public\".ST_", postgis + ".ST_").Replace("\"public\".geom", postgis + ".geom");

        var text = Text(null, "env:CITY_DB", 0, [.. In("z\"z"), .. In("aa")]);

        var expected =
            "# Left out: 6 tables, grouped by reason.\n"
            + For(srid, geography, "\"aa\"")
            + For(srid, geography, "\"z\"\"z\"")
            + For(geography, end, "\"aa\"")
            + For(geography, end, "\"z\"\"z\"");
        Assert.Equal(expected[..^1], text[text.IndexOf("# Left out")..]);
    }

    /// <summary>Only a table that the listing shows as closed has a statement of its own: one GRANT, to read it.</summary>
    [Fact]
    public void Names_of_an_attacker_reach_no_statement()
    {
        string[] names =
        [
            "a\ngrant all on x to y;",
            "a\r\nlayers:\r\n  x: { source: city_db, table: a.b }",
            "a\u2028server: { title: x }",
            "\u202ea",
            "a # b: \"c\"",
            "x\"; drop table y; --",
            "x\" to public; --",
            "<table>",
            "{table} {0}",
            "$(id)`id`\\",
            "# Tables:",
            "mvk1_" + new string('a', 43),
        ];
        var closed = names.Select(n => LeftOut(NoRight, "s", n)).ToArray();
        SurveyedTable[] tables =
        [
            .. closed,
            .. Enum.GetValues<TableProblemKind>()
                .Where(k => k != NoRight)
                .SelectMany(k => names.Select(n => LeftOut(k, "s", $"{n} {k}") with { PostGisSchema = "p" })),
            .. names.Select(n => Layer("s", n + " layer") with { OtherGeometries = [n], KeyCandidates = [n] }),
        ];

        var lines = Lines(tables); // it also reads back as the meant layers

        string[] grants =
        [
            .. closed
                .Where(t => Draft.Visible(t.Name) == t.Name)
                .Select(t => $"#   GRANT SELECT ON {t.QuotedName} TO <user>;"),
        ];
        Assert.Equal(7, grants.Length);
        Assert.Equal(grants, lines.Where(l => l.StartsWith("#   GRANT SELECT ON \"")));
        var others = lines.Where(IsStatement).Except(grants).ToArray();
        Assert.All(tables, t => Assert.DoesNotContain(others, l => l.Contains(Draft.Visible(t.QuotedName))));
        Assert.DoesNotContain(lines, l => l.Contains("ALL TABLES", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Does not depend on the clock: five times the tables may allocate about five times as much, not 25 times.</summary>
    [Fact]
    public void The_work_grows_linearly_with_the_number_of_tables()
    {
        // Every layer gets the same name with another number, and every sixth table is left out.
        static Survey Of(int count) =>
            new(
                [
                    .. Enumerable
                        .Range(0, count)
                        .Select(i =>
                            i % 6 == 0
                                ? LeftOut(NoRight, "s", $"{(char)(0x4e00 + i)}")
                                : Layer("s", $"{(char)(0x4e00 + i)}")
                        ),
                ],
                0,
                false
            );
        static long Allocated(Survey survey)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            DraftWords.Of(survey, null, "env:CITY_DB");
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        var (small, large) = (Of(1000), Of(5000));
        Allocated(Of(100)); // one-time tables are not counted
        var ratio = (double)Allocated(large) / Allocated(small);

        Assert.True(ratio is > 3 and < 8, $"5,000 tables allocated {ratio:N1} times what 1,000 did, expected about 5.");
        var words = DraftWords.Of(large, null, "env:CITY_DB");
        Assert.Contains(
            "# 4,166 layers. 834 tables are left out: see the end of this file.",
            Draft.Write("env:CITY_DB", words.Header, words.Layers, words.LeftOut)
        );
    }
}
