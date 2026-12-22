using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis;

namespace Mapvolt.Host.Tests;

/// <summary>Surveys made by hand, and the draft that comes out of them.</summary>
internal static class DraftWordsRig
{
    /// <summary>Of a table that needs no note.</summary>
    public static readonly LayerFacts Facts = new(
        Crs(3857),
        GeometryKind.Line,
        ["id"],
        KeyIsUnique: true,
        EstimatedRows: 1,
        new Box(0, 0, 1000, 1000),
        PolygonsOverlap: null,
        Columns: [],
        Warnings: []
    );

    public static Crs Crs(int srid) => new($"EPSG:{srid}", srid == 4326, srid == 4326, 1, default);

    public static SurveyedTable Layer(string schema, string name) =>
        Named(new(schema, name, "", "geom", [], null, Facts, null, false, false, "public", []), schema, name);

    public static SurveyedTable LeftOut(TableProblemKind kind, string schema, string name, int srid = 5254) =>
        Layer(schema, name) with
        {
            Facts = null,
            Problem = new(kind, "It failed.", kind == TableProblemKind.OtherSrid ? srid : null),
        };

    public static SurveyedTable Named(SurveyedTable table, string schema, string name) =>
        table with
        {
            Schema = schema,
            Name = name,
            QuotedName = $"{PostGisSurvey.Quote(schema)}.{PostGisSurvey.Quote(name)}",
        };

    /// <summary>A file written by hand from the agreed texts.</summary>
    public static string Expected(string file) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "drafts", file + ".yaml"));

    /// <summary>The draft. The reader of the server finds each table that was checked and that it can hold, in order.</summary>
    public static string Text(string? schema, string reference, int without, params SurveyedTable[] tables)
    {
        var words = DraftWords.Of(new Survey([.. tables], without, WideRights: false), schema, reference);
        var text = Draft.Write(reference, words.Header, words.Layers, words.LeftOut);
        Assert.NotNull(text);
        var document = ConfigurationDocument.Parse(text).Document;
        var meant = tables.Where(t => t.Facts is not null && Draft.CanHold(t.Schema, t.Name, t.Geometry));
        Assert.Equal(meant.Select(t => $"{t.Schema}.{t.Name}"), document!.Layers.Select(l => l.Table));
        return text;
    }

    public static string[] Lines(params SurveyedTable[] tables) => Text(null, "env:CITY_DB", 0, tables).Split('\n');
}
