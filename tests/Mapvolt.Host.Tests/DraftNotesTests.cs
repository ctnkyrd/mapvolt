using Mapvolt.Core;
using Mapvolt.Sources.PostGis;
using static Mapvolt.Host.Tests.DraftWordsRig;

namespace Mapvolt.Host.Tests;

/// <summary>The comments of a layer in a draft: each one at the edge of its condition, and all in their order.</summary>
[Trait("Package", "Draft")]
public sealed class DraftNotesTests
{
    /// <summary>The comments of the last layer.</summary>
    private static string[] Notes(params SurveyedTable[] tables) =>
        [
            .. Lines(tables)
                .Where(l => l.StartsWith("    # ") || l.StartsWith("    title:"))
                .Reverse()
                .Skip(1)
                .TakeWhile(l => !l.StartsWith("    title:"))
                .Reverse()
                .Select(l => l[6..]),
        ];

    [Theory]
    [InlineData(3857, -180, -180, 180, 180, true)]
    [InlineData(3857, 0, 0, 0, 0, true)]
    [InlineData(3857, -180.001, 0, 1, 1, false)]
    [InlineData(3857, 0, -180.001, 1, 1, false)]
    [InlineData(3857, 0, 0, 180.001, 1, false)]
    [InlineData(3857, 0, 0, 1, 180.001, false)]
    [InlineData(4326, -180, -90, 180, 90, false)]
    [InlineData(4326, -180.001, 0, 1, 1, true)]
    [InlineData(4326, 0, -90.001, 1, 1, true)]
    [InlineData(4326, 0, 0, 180.001, 1, true)]
    [InlineData(4326, 0, 0, 1, 90.001, true)]
    public void An_extent_that_does_not_fit_the_SRID_is_noted(
        int srid,
        double x,
        double y,
        double toX,
        double toY,
        bool noted
    )
    {
        var notes = Notes(
            Layer("s", "a") with
            {
                Facts = Facts with { Crs = Crs(srid), Extent = new Box(x, y, toX, toY) },
            }
        );

        var first =
            srid == 3857
                ? "CHECK THE SRID: it says 3857 (metres), but all shapes lie within 180 units of the origin, as degrees would."
                : "CHECK THE SRID: it says 4326 (degrees), but shapes lie beyond 180 or 90, as metres would.";
        string[] expected = [first, "If it is wrong, correct it in the database. srid in this file cannot replace it."];
        Assert.Equal(noted ? expected : [], notes);
    }

    /// <summary>
    /// A column that is known to be unique and never NULL is the key already. So no other one is named: it would look
    /// like advice, and nobody has checked it. A view cannot have a primary key, and the draft does not know views.
    /// </summary>
    [Theory]
    [InlineData]
    [InlineData("name")]
    [InlineData("gid", "class", "name", "usage", "kind", "note")]
    public void Without_a_key_no_column_is_named_and_the_text_says_that_none_was_checked(params string[] columns)
    {
        var table = Layer("s", "a") with { KeyCandidates = [.. columns] };

        Assert.Empty(Notes(table));
        var notes = Notes(table with { Facts = Facts with { Key = [] } });

        Assert.Equal(2, notes.Length);
        Assert.All(columns, c => Assert.DoesNotContain($"\"{c}\"", string.Join('\n', notes), StringComparison.Ordinal));
        Assert.Contains("add key: <column>", notes[1], StringComparison.Ordinal);
        Assert.Contains("unique and never NULL", notes[1], StringComparison.Ordinal);
        Assert.Matches("not check", notes[1]);
        Assert.DoesNotContain("primary key", notes[1], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void All_notes_of_a_layer_in_their_order()
    {
        var first = Layer("osm", "roads");
        var table = Layer("public", "osm_roads") with
        {
            Facts = Facts with { Key = [], OnlyKind = GeometryKind.Empty, Extent = new Box(26, 36, 45, 42) },
            SridFromRows = 3857,
            OtherGeometries = ["b", "c"],
        };

        string[] starts =
        [
            "CHECK THE SRID",
            "If it is wrong",
            "NAME: ",
            "Clients that ask",
            "No key",
            "For WFS",
            "The geometry column declares",
            "The geometry column can hold",
            "Other geometry columns: \"b\", \"c\". To use one, change geometry. If the server cannot use it, it does not start.",
        ];
        var notes = Notes(first, table);
        Assert.Equal(starts, notes.Zip(starts, (n, s) => n.StartsWith(s) ? s : n));
        Assert.Equal(starts.Length, notes.Length);
        var unknown = Notes(first, table with { Facts = table.Facts! with { Extent = null } });
        Assert.Equal(
            [
                .. notes[2..],
                "No extent found (the table is empty, large or slow), so WMS clients zoom to the whole world.",
                "If you know the extent, add: extent: [<west>, <south>, <east>, <north>] in the units of the table.",
            ],
            unknown
        );
    }

    [Fact]
    public void A_name_with_a_number_names_the_table_that_has_it_without()
    {
        SurveyedTable[] tables =
        [
            Layer("osm", "a"),
            Layer("public", "b_2"),
            Layer("public", "osm a"),
            Layer("public", "osm_a_2"),
        ];

        Assert.Empty(Notes(tables[..2])); // the number is its own
        Assert.Equal(
            "NAME: \"osm\".\"a\" already has the layer name osm_a, so this layer is osm_a_2.",
            Notes(tables[..3])[0]
        );
        string[] last =
        [
            "NAME: \"public\".\"osm a\" already has the layer name osm_a_2, so this layer is osm_a_2_2.",
            "Clients that ask for osm_a_2 get \"public\".\"osm a\". Check that this is what you want.",
        ];
        Assert.Equal(last, Notes(tables));
    }
}
