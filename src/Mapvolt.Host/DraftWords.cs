using System.Collections.Immutable;
using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis;

namespace Mapvolt.Host;

/// <summary>
/// What the comments of a draft say about a survey. Each text is one line without its <c>#</c>. The writer of the draft
/// makes every line safe to show, so names go in as they are.
/// </summary>
/// <param name="Reasons">How many tables are left out for which reason, in the order of the file.</param>
/// <param name="NotChecked">The tables that were not checked in time, wherever they stand.</param>
internal sealed record DraftWords(
    ImmutableArray<string> Header,
    ImmutableArray<DraftLayer> Layers,
    ImmutableArray<DraftSection> LeftOut,
    ImmutableArray<string> Reasons,
    int NotChecked
)
{
    // In the order of the sections in the file.
    private static readonly ImmutableArray<(TableProblemKind Kind, string Words)> _reasons =
    [
        (TableProblemKind.OtherSrid, "in another SRID"),
        (TableProblemKind.Geography, "with the type geography"),
        (TableProblemKind.NoSrid, "without an SRID"),
        (TableProblemKind.NoRight, "that the user of the connection may not read"),
        (TableProblemKind.Name, "with a name that needs a look"),
        (TableProblemKind.Surface, "with surfaces"),
        (TableProblemKind.TimedOut, "not checked in time"),
        (TableProblemKind.Other, "for other reasons"),
    ];

    public static DraftWords Of(Survey survey, string? schema, string reference)
    {
        var places = survey.Tables.ToLookup(PlaceOf);
        var published = places[null].ToArray();
        ImmutableArray<string> reasons =
        [
            .. _reasons.Where(r => places.Contains(r.Kind)).Select(r => $"{places[r.Kind].Count():N0} {r.Words}"),
        ];
        var notChecked = survey.Tables.Count(t => t.Problem?.Kind == TableProblemKind.TimedOut);
        DraftSection[] leftOut = [.. SectionsOf(places, schema, reference)];
        if (leftOut.Length > 0)
        {
            var first = $"Left out: {Counted(survey.Tables.Length - published.Length, "table")}, grouped by reason.";
            leftOut[0] = leftOut[0] with { Heading = leftOut[0].Heading.Insert(0, first) };
        }

        var header = HeaderOf(survey, schema, published.Length, reasons, notChecked);
        return new(header, LayersOf(published), [.. leftOut], reasons, notChecked);
    }

    /// <summary>For the header of the draft and for the terminal. Null: there are none.</summary>
    internal static string? PartitionLine(int count) =>
        count switch
        {
            0 => null,
            1 => "1 partition is not listed, because it is part of a partitioned table.",
            _ => $"{count:N0} partitions are not listed, because each is part of a partitioned table.",
        };

    /// <summary>Null: a layer. Else the section; a hidden name never gets into one with statements.</summary>
    private static TableProblemKind? PlaceOf(SurveyedTable table)
    {
        var kind = table.Problem?.Kind;
        var canHold = kind != TableProblemKind.NoRight && Draft.CanHold(table.Schema, table.Name, table.Geometry);
        if (table.Facts is not null && canHold)
        {
            return null;
        }

        string[] names = [table.Schema, table.Name, table.Geometry, table.PostGisSchema];
        var isHidden = names.Any(n => Draft.Visible(n) != n);
        return !isHidden && (canHold || kind == TableProblemKind.NoRight) ? kind : TableProblemKind.Name;
    }

    private static ImmutableArray<string> HeaderOf(
        Survey survey,
        string? schema,
        int layers,
        ImmutableArray<string> reasons,
        int notChecked
    )
    {
        const string Nothing = "NOTHING IS PUBLISHED: this draft has no layers.";
        var total = survey.Tables.Length;
        var lines = ImmutableArray.CreateBuilder<string>();
        if (notChecked > 0)
        {
            lines.Add($"NOT COMPLETE: {Counted(notChecked, "table")} not checked in time. See the end of this file.");
        }

        string[] only = schema is null ? [] : [$"Only the schema \"{schema}\" was read."];
        string[] partitions = PartitionLine(survey.Partitions) is { } line ? [line] : [];
        if (layers > 0)
        {
            var left = (total - layers) switch
            {
                0 => "No table is left out.",
                1 => "1 table is left out: see the end of this file.",
                var n => $"{n:N0} tables are left out: see the end of this file.",
            };
            var others = survey.WithoutGeometry;
            var has = others == 1 ? "has" : "have";
            var without = others == 0 ? "" : $" {Counted(others, "table")} {has} no geometry or geography column.";
            lines.AddRange(
                "Draft by mapvolt init. Read it before you use it: without clients, every layer in it is public.",
                "init made a layer of every table that it could publish. Delete the layers that must stay private.",
                "WFS gives out every column that the user of the connection may read, also columns added later. List the wanted ones with properties.",
                "init did not read the values of the other columns. A view can still fail there, at a request: try its WFS layer once."
            );
            lines.AddRange(only);
            lines.Add($"{Counted(layers, "layer")}. {left}{without}");
            lines.AddRange(partitions);
            lines.Add("Start the server with: mapvolt serve --config <this file>");
        }
        else if (total > 0)
        {
            lines.Add(Nothing);
            lines.AddRange(only);
            lines.Add(
                total == 1
                    ? "The only table with a geometry or geography column did not become a layer:"
                    : $"None of the {total:N0} tables with a geometry or geography column became a layer:"
            );
            lines.AddRange(reasons.Select(r => "  " + r));
            lines.AddRange(partitions);
            lines.Add("The end of this file says what to do. Then run mapvolt init again, into a new file.");
            lines.Add("The server starts with this file, but it has no map to show.");
        }
        else
        {
            lines.Add(Nothing);
            lines.Add(
                schema is null
                    ? "No table or view in this database has a geometry or geography column."
                    : $"No table or view in schema \"{schema}\" has a geometry or geography column."
            );
            lines.AddRange(partitions);
            lines.Add(
                schema is null ? "Check that the connection names the right database." : "Check the name of the schema."
            );
        }

        return lines.ToImmutable();
    }

    private static ImmutableArray<DraftLayer> LayersOf(SurveyedTable[] tables)
    {
        ImmutableArray<DraftLayer> layers =
        [
            .. tables.Select(t => new DraftLayer(t.Schema, t.Name, t.Geometry, t.SridFromRows, t.Facts!.OnlyKind, [])),
        ];
        var names = Draft.LayerNames(layers);
        var holders = names.Zip(tables).ToDictionary(p => p.First, p => p.Second.QuotedName, StringComparer.Ordinal);
        return
        [
            .. layers.Select(
                (layer, i) =>
                    layer with
                    {
                        Notes = [.. NotesOf(tables[i], names[i], Draft.LayerNames([layer])[0], holders)],
                    }
            ),
        ];
    }

    // In their order. alone: the name without the other tables. holders: the table behind each layer name.
    private static IEnumerable<string> NotesOf(
        SurveyedTable table,
        string name,
        string alone,
        Dictionary<string, string> holders
    )
    {
        var facts = table.Facts!;
        if (facts.Extent is { } box && DoubtAboutSrid(facts.Crs.Id, box) is { } doubt)
        {
            yield return doubt;
            yield return "If it is wrong, correct it in the database. srid in this file cannot replace it.";
        }

        if (name != alone) // a table before this one has the name, so this one got a number
        {
            var holder = holders[alone];
            yield return $"NAME: {holder} already has the layer name {alone}, so this layer is {name}.";
            yield return $"Clients that ask for {alone} get {holder}. Check that this is what you want.";
        }

        if (facts.Key.IsEmpty)
        {
            yield return "No key: maps work, WFS does not offer this layer.";
            // No column is named: a column that is known to fit is the key already.
            yield return "For WFS, add key: <column> to this layer, with a column whose values are unique and never NULL. init did not check any column for this.";
        }

        if (table.SridFromRows is { } srid)
        {
            yield return $"The geometry column declares no SRID. The first rows say {srid}, so srid is written below.";
        }

        if (facts.OnlyKind is null or GeometryKind.Empty)
        {
            yield return "The geometry column can hold several kinds of shapes, so the rule has a part for each.";
        }

        if (table.OtherGeometries is { Length: > 0 } others)
        {
            var found = others.Length == 1 ? "Other geometry column" : "Other geometry columns";
            yield return $"{found}: {Quoted(others)}. To use one, change geometry. If the server cannot use it, it does not start.";
        }

        if (facts.Extent is null)
        {
            yield return "No extent found (the table is empty, large or slow), so WMS clients zoom to the whole world.";
            yield return "If you know the extent, add: extent: [<west>, <south>, <east>, <north>] in the units of the table.";
        }
    }

    private static string? DoubtAboutSrid(string crs, Box box) =>
        crs switch
        {
            "EPSG:3857" when box is { MinX: >= -180, MinY: >= -180, MaxX: <= 180, MaxY: <= 180 } =>
                "CHECK THE SRID: it says 3857 (metres), but all shapes lie within 180 units of the origin, as degrees would.",
            "EPSG:4326" when box.MinX < -180 || box.MaxX > 180 || box.MinY < -90 || box.MaxY > 90 =>
                "CHECK THE SRID: it says 4326 (degrees), but shapes lie beyond 180 or 90, as metres would.",
            _ => null,
        };

    private static string Quoted(IEnumerable<string> names) => string.Join(", ", names.Select(PostGisSurvey.Quote));

    internal static string Counted(int count, string noun) => $"{count:N0} {noun}{(count == 1 ? "" : "s")}";

    private static IEnumerable<DraftSection> SectionsOf(
        ILookup<TableProblemKind?, SurveyedTable> places,
        string? schema,
        string reference
    )
    {
        // A recipe names the schema of PostGIS, so tables with another one have a recipe of their own.
        foreach (var group in ByPostGis(places[TableProblemKind.OtherSrid]))
        {
            SurveyedTable[] tables = [.. group];
            var recipe = OtherSridText(Counted(tables.Length, "table"), PostGisSurvey.Quote(group.Key));
            yield return new([.. Lines(recipe), .. MarksLine(tables)], []);
            foreach (var srid in tables.GroupBy(t => t.Problem!.Srid).OrderBy(g => g.Key))
            {
                yield return new(
                    [$"SRID {srid.Key}: {Counted(srid.Count(), "table")}"],
                    [.. srid.Select(t => Item(t, "geometry") + Marks(t))]
                );
            }
        }

        foreach (var group in ByPostGis(places[TableProblemKind.Geography]))
        {
            SurveyedTable[] tables = [.. group];
            var recipe = GeographyText(Counted(tables.Length, "table"), PostGisSurvey.Quote(group.Key));
            yield return new(
                [.. Lines(recipe), .. MarksLine(tables), "Tables:"],
                [.. tables.Select(t => Item(t, "geography") + Marks(t))]
            );
        }

        (TableProblemKind Kind, Func<string, string> Heading, Func<SurveyedTable, string> Item)[] others =
        [
            (TableProblemKind.NoSrid, n => NoSridText(n, Draft.SourceName(reference)), t => Item(t, "geometry")),
            (TableProblemKind.NoRight, NoRightText, Grant),
            (TableProblemKind.Name, NamesText, t => t.QuotedName + Marks(t)),
            (
                TableProblemKind.Surface,
                n => $"Surfaces (TIN, triangle, polyhedral surface): {n}. Mapvolt does not draw them.",
                t => t.QuotedName
            ),
            (TableProblemKind.TimedOut, n => NotCheckedText(n, schema), t => t.QuotedName),
            (TableProblemKind.Other, OtherText, t => $"{t.QuotedName}: {t.Problem!.Text}"),
        ];
        foreach (var (kind, heading, item) in others)
        {
            if (places.Contains(kind))
            {
                var tables = Counted(places[kind].Count(), "table");
                yield return new(Lines(heading(tables)), [.. places[kind].Select(item)]);
            }
        }
    }

    private static IEnumerable<IGrouping<string, SurveyedTable>> ByPostGis(IEnumerable<SurveyedTable> tables) =>
        tables.GroupBy(t => t.PostGisSchema).OrderBy(g => g.Key, StringComparer.Ordinal);

    private static ImmutableArray<string> Lines(string text) => [.. text.ReplaceLineEndings("\n").Split('\n')];

    private static string Item(SurveyedTable table, string type) =>
        $"{table.QuotedName}  {type} {PostGisSurvey.Quote(table.Geometry)}";

    private static string Grant(SurveyedTable table)
    {
        var column = table.RightsOnColumns ? $" ({PostGisSurvey.Quote(table.Geometry)})" : "";
        return $"GRANT SELECT{column} ON {table.QuotedName} TO <user>;";
    }

    private static string Marks(SurveyedTable table)
    {
        var marks =
            (table.RightsOnColumns ? ", rights on single columns" : "")
            + (table.RowSecurity ? ", row level security" : "")
            + (table.Problem?.Kind == TableProblemKind.NoRight ? ", no right to read" : "");
        return marks.Length == 0 ? "" : "  " + marks[2..];
    }

    private static string[] MarksLine(SurveyedTable[] tables) =>
        tables.Any(t => t.RightsOnColumns || t.RowSecurity)
            ?
            [
                "Marks: \"rights on single columns\" means that <user> may not read the whole table. \"row level security\" means that rows may be hidden from <user>.",
            ]
            : [];

    private static string OtherSridText(string tables, string postgis) => $"""
        Another SRID: {tables}. This version reads EPSG:3857 and EPSG:4326 only.
        A view that transforms the shapes can be a layer. Read these three warnings first:
          1. Keep security_invoker: the view then shows <user> only what <user> may read in the table. PostgreSQL 14 and older do not know it. Without it the view passes on every row and every column that it names, also closed ones.
          2. CREATE INDEX blocks writes until it is done. On a table in use write CREATE INDEX CONCURRENTLY (not if partitioned).
          3. A view or foreign table takes no index: skip CREATE INDEX for it, and index the table behind it.
        Then run in psql, for each table, as its owner:
          CREATE INDEX <index> ON <table> USING gist ({postgis}.ST_Transform(<geometry>, 3857));
          CREATE VIEW <schema>.<view> WITH (security_invoker = true) AS SELECT <key>, <columns>, {postgis}.ST_Transform(<geometry>, 3857) AS geom FROM <table>;
          GRANT SELECT ON <schema>.<view> TO <user>;
        Replace every <...>:
          <table> <geometry>  as in the list below
          <schema>            the schema of the table
          <index> <view>      new names, for example the table name with _3857
          <key>               a column that is unique and never NULL, usually the primary key. WFS needs it.
          <columns>           the other columns that may be public
          <user>              the Username of your connection
        Keep {postgis}.ST_Transform(<geometry>, 3857) the same in both statements, or every map reads the whole table.
        To undo: DROP VIEW <schema>.<view>; DROP INDEX <schema>.<index>;
        After that: run mapvolt init again, into a new file. Your edits in this file are not carried over.
        In the new file, add key: <key> to the layer of each view. serve then warns that no unique index shows
        the key is unique. For a view this is expected. The tables below stay left out, which is expected too.
        """;

    private static string GeographyText(string tables, string postgis) => $"""
        Type geography: {tables}. This version reads the type geometry only.
        A view that converts the column can be a layer. Read these two warnings first:
          1. Keep security_invoker: the view then shows <user> only what <user> may read in the table. PostgreSQL 14 and older do not know it. Without it the view passes on every row and every column that it names, also closed ones.
          2. CREATE INDEX blocks writes until it is done. On a table in use write CREATE INDEX CONCURRENTLY (not if partitioned). A view or foreign table takes no index.
        Then run in psql, for each table, as its owner:
          CREATE INDEX <index> ON <table> USING gist ((<geography>::{postgis}.geometry));
          CREATE VIEW <schema>.<view> WITH (security_invoker = true) AS SELECT <key>, <columns>, <geography>::{postgis}.geometry AS geom FROM <table>;
          GRANT SELECT ON <schema>.<view> TO <user>;
        Replace every <...>. <key> is a column that is unique and never NULL, <columns> are the other columns that may be public, and <user> is the Username of your connection.
        To undo: DROP VIEW <schema>.<view>; DROP INDEX <schema>.<index>;
        Then run mapvolt init again, into a new file, and add key: <key> to the layer of each view.
        """;

    private static string NoSridText(string tables, string source) => $"""
        No SRID: {tables}. Neither the column nor its rows say where on the earth the shapes lie.
        An empty table has no rows to ask: fill it, then run mapvolt init again.
        If you know that the shapes are in EPSG:3857 or EPSG:4326, add the table under layers like this:
          <name>:
            source: {source}
            table: "<schema>.<table>"
            geometry: "<geometry>"
            srid: <3857 or 4326>
        A wrong srid draws the shapes in the wrong place, without an error.
        In another system, set the SRID in the database first, as the owner of the table, then run mapvolt init again.
        Tables:
        """;

    private static string NoRightText(string tables) => $"""
        No right to read: {tables}.
        Grant only what may be public: after a grant, mapvolt init can make a public layer of the table.
        The user of the connection needs SELECT on the table, and USAGE on its schema and on the schema of PostGIS.
        Only if a schema is closed:
          GRANT USAGE ON SCHEMA <schema> TO <user>;
        <user> is the Username of your connection.
        To undo a line that you ran: the same line with REVOKE in place of GRANT, and FROM in place of TO.
        Run the lines that you want, then run mapvolt init again, into a new file:
        """;

    private static string NamesText(string tables) => $"""
        Names that a document cannot hold, or that hold a character you cannot see: {tables}. For example a dot, or a double quote at the start.
        A character that you cannot see stands here as \u200B. Such a table is not the one that has the same name without it. Check first who owns it, and do not query it as a superuser: a view runs code of whoever made it.
        Create a view with a plain name, grant the user of the connection SELECT on it, and run mapvolt init again, into a new file.
        Write CREATE VIEW ... WITH (security_invoker = true), so that the view shows only what that user may read in the table.
        PostgreSQL 14 and older do not know it. Without it the view passes on every row and every column that it names, also closed ones.
        """;

    private static string NotCheckedText(string tables, string? schema) =>
        $"""
        Not checked: {tables}. They are not layers, and nothing is known about them.
        One statement took more than 10 s, one table more than 30 s, or the whole run more than 10 minutes.
        Run mapvolt init again when the database is less busy, into a new file{(
            schema is null ? ", or with --schema for one schema at a time." : ". Or add them under layers by hand."
        )}
        """;

    private static string OtherText(string tables) => $"""
        Other reasons: {tables}. Each line says what is wrong.
        If a line asks for a right or a view: do it only if the data may be public, and create a view WITH (security_invoker = true).
        Do not query such a view as a superuser to find the cause: that runs its code with all rights. The PostgreSQL log has the error. Whoever made the view can have written that error, so check it before you act on it.
        """;
}
