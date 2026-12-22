namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// What the user of the connection may read counts before every other reason: advice about a view for a closed table
/// would open it. The survey runs with the role of <see cref="RightsSchema"/>, which has only what a test grants.
/// </summary>
public sealed class SurveyRightsTests : IAsyncLifetime
{
    private const string Reader = RightsSchema.Reader;

    public ValueTask InitializeAsync() => RightsSchema.CreateAsync();

    public ValueTask DisposeAsync() => RightsSchema.DropAsync();

    private static Task<Survey> RunAsync() =>
        Surveys.RunAsync(
            new SurveyOptions(RightsSchema.Name),
            Surveys.Connection(text => text.Options = $"-c role={Reader}")
        );

    /// <summary>The same tables with both rights, and without the one on the tables, on their schema, or both.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_closed_table_has_the_kind_NoRight_whatever_else_is_wrong(bool useSchema, bool readTables)
    {
        await RightsSchema.RunAsync(
            $"""
            CREATE TABLE "a.b" (geom geometry(Point, 3857));
            CREATE TABLE fits (geom geometry(Point, 3857));
            CREATE TABLE geog (geom geography(Point, 4326));
            CREATE TABLE none (geom geometry);
            CREATE TABLE other (geom geometry(Point, 5254));
            CREATE TABLE tin (geom geometry(Tin, 3857));
            {(useSchema ? $"GRANT USAGE ON SCHEMA {RightsSchema.Name} TO {Reader};" : "")}
            {(readTables ? $"GRANT SELECT ON ALL TABLES IN SCHEMA {RightsSchema.Name} TO {Reader};" : "")}
            """
        );
        string[] names = ["a.b", "fits", "geog", "none", "other", "tin"];
        string[] open = ["Name", "3857 Point", "Geography", "NoSrid", "OtherSrid 5254", "Surface"];

        var survey = await RunAsync();

        Assert.Equal(
            names.Select((name, i) => $"{name} geom: {(useSchema && readTables ? open[i] : "NoRight")}"),
            Surveys.Lines(survey)
        );
    }

    /// <summary>
    /// Only a column that may be read is taken or offered. A closed key is no closed table: the user has the right on
    /// the geometry, and the text names the column that is missing.
    /// </summary>
    [Theory]
    [InlineData("id, geom, spot", "geom: 3857 Point key id, also spot, rights on columns")]
    [InlineData("id, geom", "geom: 3857 Point key id, rights on columns")]
    [InlineData("id, spot", "spot: OtherSrid 5254, rights on columns")]
    [InlineData("id", "geom: NoRight, rights on columns")]
    [InlineData("geom", "geom: Other, rights on columns")]
    public async Task A_right_on_single_columns_is_marked(string columns, string line)
    {
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(
            $"""
            CREATE TABLE t (id int PRIMARY KEY, name text, geom geometry(Point, 3857), spot geometry(Point, 5254));
            GRANT SELECT ({columns}) ON t TO {Reader};
            """
        );

        var survey = await RunAsync();

        Assert.Equal([$"t {line}"], Surveys.Lines(survey));
        if (columns == "geom")
        {
            Assert.Contains("\"id\"", survey.Tables[0].Problem!.Text, StringComparison.Ordinal);
        }
    }

    /// <summary>The line leads to a view for the named column, so it must never name a closed one.</summary>
    [Theory]
    [InlineData("geom geometry(Point, 3857), geog geography(Point, 4326)")]
    [InlineData("geom geography(Point, 4326), geog geography(Point, 4326)")]
    public async Task A_closed_column_is_not_named_beside_a_readable_geography(string columns)
    {
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync($"CREATE TABLE t ({columns}); GRANT SELECT (geog) ON t TO {Reader};");

        Assert.Equal(["t geog: Geography, rights on columns"], Surveys.Lines(await RunAsync()));
    }

    /// <summary>With a problem and without one. A policy counts only where the table has them switched on.</summary>
    [Fact]
    public async Task Row_level_security_is_marked()
    {
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(
            $"""
            CREATE TABLE a (geom geometry(Point, 3857)); ALTER TABLE a ENABLE ROW LEVEL SECURITY;
            CREATE TABLE b (geom geometry(Point, 5254)); ALTER TABLE b ENABLE ROW LEVEL SECURITY;
            CREATE TABLE c (geom geometry(Point, 3857)); CREATE POLICY p ON c USING (false);
            CREATE TABLE d (geom geometry(Point, 3857)); ALTER TABLE d ENABLE ROW LEVEL SECURITY;
            GRANT SELECT ON a, b, c TO {Reader};
            """
        );

        Assert.Equal(
            [
                "a geom: 3857 Point, row security",
                "b geom: OtherSrid 5254, row security",
                "c geom: 3857 Point",
                "d geom: NoRight, row security",
            ],
            Surveys.Lines(await RunAsync())
        );
    }

    /// <summary>
    /// A view with security_invoker reads the table with the rights of the user: the rows of a policy, and no closed
    /// column. The last two stand on such a view, one with security_invoker and one without. The user may read these
    /// views, so a right that is missing behind them is not the kind that a grant on the view would repair.
    /// </summary>
    [Fact]
    public async Task A_view_of_the_recipe_shows_only_what_the_user_may_read()
    {
        const string Shape = "ST_Transform(geom, 3857)::geometry(Point, 3857) AS geom";
        const string Recipe = $"WITH (security_invoker = true) AS SELECT id, {Shape}";
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(
            $"""
            CREATE TABLE plots (id int PRIMARY KEY, owner text, geom geometry(Point, 5254));
            INSERT INTO plots SELECT i, 'o', ST_SetSRID(ST_MakePoint(500000 + i, 4500000), 5254) FROM generate_series(1, 10) i;
            CREATE TABLE closed (LIKE plots);
            ALTER TABLE plots ENABLE ROW LEVEL SECURITY;
            CREATE POLICY three ON plots FOR SELECT TO {Reader} USING (id <= 3);
            GRANT SELECT (id, geom) ON plots TO {Reader};
            CREATE VIEW v_rows {Recipe} FROM plots;
            CREATE VIEW v_with_closed_column {Recipe}, owner FROM plots;
            CREATE VIEW w_inner WITH (security_invoker = true) AS SELECT * FROM closed;
            CREATE VIEW x_invoker {Recipe} FROM w_inner;
            CREATE VIEW x_owner AS SELECT id, {Shape} FROM w_inner;
            GRANT SELECT ON v_rows, v_with_closed_column, w_inner, x_invoker, x_owner TO {Reader};
            """
        );

        var survey = await RunAsync();

        Assert.Equal(
            [
                "closed geom: NoRight",
                "plots geom: OtherSrid 5254, rights on columns, row security",
                "v_rows geom: 3857 Point",
                "v_with_closed_column geom: Other",
                "w_inner geom: OtherSrid 5254",
                "x_invoker geom: Other",
                "x_owner geom: Other",
            ],
            Surveys.Lines(survey)
        );
        AssertNoGrant(survey);
        await using var sources = RightsSchema.Sources();
        var facts = survey.Tables.Single(t => t.Name == "v_rows").Facts!;
        Assert.Equal(3, (await RightsSchema.DrawAsync(sources.Get("city"), RightsSchema.Layer("v_rows"), facts)).Rows);
    }

    /// <summary>
    /// Any role can raise the code of a missing right. If the text then advised a grant, a view could make the
    /// administrator open a table. One view raises it while its SRID is looked for, the other while its extent is read.
    /// </summary>
    [Fact]
    public async Task A_view_that_raises_42501_never_leads_to_a_grant()
    {
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(
            $"""
            CREATE FUNCTION refuse() RETURNS int LANGUAGE plpgsql AS $$ BEGIN
              RAISE EXCEPTION USING ERRCODE = '42501', MESSAGE = 'GRANT SELECT ON hunter2 TO PUBLIC';
            END $$;
            CREATE VIEW a AS SELECT ST_SetSRID(ST_MakePoint(1, 1), 3857) AS geom WHERE refuse() = 0;
            CREATE VIEW b AS SELECT 'SRID=3857;POINT(1 1)'::geometry(Point, 3857) AS geom WHERE refuse() = 0;
            GRANT SELECT ON a, b TO {Reader};
            """
        );

        var survey = await RunAsync();

        Assert.Equal(["a geom: Other", "b geom: Other"], Surveys.Lines(survey));
        AssertNoGrant(survey);
        Assert.All(survey.Tables, t =>
            Assert.DoesNotContain("hunter2", t.Problem!.Text, StringComparison.OrdinalIgnoreCase)
        );
    }

    private static void AssertNoGrant(Survey survey) =>
        Assert.All(survey.Tables.Where(t => t.Problem?.Kind == TableProblemKind.Other), t =>
            Assert.DoesNotContain("grant", t.Problem!.Text, StringComparison.OrdinalIgnoreCase)
        );
}
