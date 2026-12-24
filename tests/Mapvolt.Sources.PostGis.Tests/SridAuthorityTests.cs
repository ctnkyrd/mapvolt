using System.Globalization;
using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// An SRID is the number of an EPSG code only if <c>spatial_ref_sys</c> says so. Other programs use the real table, so
/// no test changes it: a proxy lets the server read one of the same name in the schema <c>refsys</c>. The missing right
/// is an error with its SQLSTATE there, because the real one needs a role and a REVOKE for the whole database.
/// </summary>
public sealed class SridAuthorityTests : IAsyncLifetime
{
    private const string Drop = "SET client_min_messages = warning; DROP SCHEMA IF EXISTS refsys CASCADE;";
    private const string Table = "\"refsys\".\"zones\"";
    private static readonly string _advice = " " + ViewAdviceTests.ForSrid("\"public\".ST_Transform(\"geom\", 3857)");
    private static readonly string _chosenAdvice = ViewAdviceTests.ForSrid(
        "\"public\".ST_Transform(\"public\".ST_SetSRID(\"geom\", 5255), 3857)",
        ", and remove srid from this layer"
    );
    private const string Risk = "If the table means another system, its data is drawn in the wrong place.";

    private const string Systems =
        "CREATE TABLE refsys.spatial_ref_sys (srid int PRIMARY KEY, auth_name varchar(256), auth_srid int);";
    private const string NoRow = $"{Systems} INSERT INTO refsys.spatial_ref_sys VALUES (5255, 'EPSG', 5255);";
    private const string NoTable = "";
    private const string NoRight = """
        CREATE FUNCTION refsys.refuse() RETURNS text LANGUAGE plpgsql AS
          $$ BEGIN RAISE EXCEPTION 'permission denied' USING ERRCODE = '42501'; END $$;
        CREATE VIEW refsys.spatial_ref_sys AS SELECT 5254 AS srid, refsys.refuse() AS auth_name, 5254 AS auth_srid;
        """;

    private static readonly LayerDefinition _layer = Layers.Layer("refsys.zones");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync($"{Drop} CREATE SCHEMA refsys;");
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync(Drop);
        }
    }

    /// <summary>One table without a fault. If its column does not declare the SRID, its row says it.</summary>
    private static Task CreateAsync(string systems, int srid = 5254, bool declared = true) =>
        ReaderDatabase.RunAsync(
            $"""
            {systems}
            CREATE TABLE refsys.zones (id int PRIMARY KEY, geom geometry{(declared ? $"(Point, {srid})" : "")});
            INSERT INTO refsys.zones VALUES (1, 'SRID={srid};POINT(1 2)');
            CREATE INDEX ON refsys.zones USING gist (geom);
            ANALYZE refsys.zones;
            """
        );

    /// <summary>A row for 5254, whose authority and number are SQL.</summary>
    private static string Row(string authority, string number) =>
        $"{Systems} INSERT INTO refsys.spatial_ref_sys VALUES (5254, {authority}, {number});";

    private static StallingProxy Proxy() => new(TestDatabase.ConnectionString()) { SystemsFrom = "refsys" };

    /// <summary>With one connection, so that what an error leaves behind meets the next statement.</summary>
    private static PostGisSources Sources(string connection) =>
        ReaderDatabase.Sources(
            limits: new PostGisLimits { MaxConnections = 1 },
            connection: connection,
            projection: new OtherSystems()
        );

    /// <summary>The text without the name of the layer. A survey says the same of the table, and knows the kind.</summary>
    private static async Task<string> RefusedAsync(string connection, int srid)
    {
        await using var sources = Sources(connection);
        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(_layer, Ct)
        );
        var survey = await Surveys.RunAsync(new SurveyOptions("refsys"), connection, systems: new OtherSystems());

        Assert.Equal(ErrorKind.UnsupportedOperation, error.Kind);
        var table = Assert.Single(survey.Tables, t => t.Name == "zones");
        Assert.Equal($"zones geom: OtherSrid {srid}", Surveys.Line(table));
        Assert.Equal(error.Message, $"Layer layer: {table.Problem!.Text}");
        return table.Problem.Text;
    }

    /// <summary><c>init</c> gets no warnings of an inspection, so the survey says this one by itself.</summary>
    [Theory]
    [InlineData(NoRow, true)]
    [InlineData(NoRight, true)]
    [InlineData(Systems + " INSERT INTO refsys.spatial_ref_sys VALUES (5254, 'EPSG', 5254);", false)]
    public async Task A_survey_says_whether_the_SRID_of_a_table_was_checked(string systems, bool notChecked)
    {
        await CreateAsync(systems);
        using var proxy = Proxy();

        var survey = await Surveys.RunAsync(
            new SurveyOptions("refsys"),
            proxy.ConnectionString,
            systems: new OtherSystems()
        );

        var table = Assert.Single(survey.Tables, t => t.Name == "zones");
        Assert.NotNull(table.Facts);
        Assert.Equal(notChecked, table.SridNotChecked);
    }

    // ---- the real table ----

    [Fact]
    public async Task A_system_that_the_projection_does_not_know_is_refused_and_nobody_asks_for_its_authority()
    {
        await CreateAsync(NoTable, 5255);
        using var proxy = Proxy();

        var text = await RefusedAsync(proxy.ConnectionString, 5255);

        Assert.Equal($"{Table} has SRID 5255, which this server does not support.{_advice}", text);
        Assert.Equal(0, proxy.SystemsAsked);
    }

    /// <summary>The projection of this test knows EPSG:102100, but PostGIS has 102100 as a code of ESRI.</summary>
    [Fact]
    public async Task A_code_of_ESRI_is_refused()
    {
        await CreateAsync(NoTable, 102100);

        var text = await RefusedAsync(TestDatabase.ConnectionString(), 102100);

        Assert.Equal($"{Table} has SRID 102100, which is \"ESRI:102100\" and not an EPSG code.{_advice}", text);
    }

    /// <summary>
    /// The table has no SRID, and the document chose one that the server does not know. A view on it has rows with SRID
    /// 3857, so the number must go: the server refuses another one than that of the rows.
    /// </summary>
    [Fact]
    public async Task A_chosen_SRID_that_the_projection_does_not_know_is_refused_with_advice_that_fits_the_table()
    {
        await CreateAsync(NoTable, 0);
        await using var sources = Sources(TestDatabase.ConnectionString());

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(_layer with { Srid = 5255 }, Ct)
        );

        Assert.Equal(ErrorKind.UnsupportedOperation, error.Kind);
        Assert.Equal(
            $"Layer layer: srid is 5255, which this server does not support. {Table} has SRID 0. {_chosenAdvice}",
            error.Message
        );
    }

    // ---- a table of our own ----

    /// <summary>The database turns the number into an int. So one that is none is its error, and not one of the reader.</summary>
    [Fact]
    public async Task The_number_may_have_another_type()
    {
        await CreateAsync(Row("'EPSG'", "5254") + " ALTER TABLE refsys.spatial_ref_sys ALTER auth_srid TYPE text;");
        using var proxy = Proxy();
        await using var sources = Sources(proxy.ConnectionString);

        Assert.Equal(OtherSystems.Zone, (await sources.Get("city").InspectAsync(_layer, Ct)).Crs);

        await ReaderDatabase.RunAsync("UPDATE refsys.spatial_ref_sys SET auth_srid = 'none'");
        await Assert.ThrowsAsync<MapvoltException>(async () => await sources.Get("city").InspectAsync(_layer, Ct));
    }

    [Theory]
    [InlineData("'EPSG'", true)]
    [InlineData("'epsg'", true)]
    [InlineData("'Epsg'", false)]
    [InlineData("' EPSG  '", true)]
    public async Task The_same_number_of_EPSG_is_accepted(string authority, bool declared)
    {
        await CreateAsync(Row(authority, "5254"), declared: declared);
        using var proxy = Proxy();
        await using var sources = Sources(proxy.ConnectionString);

        var facts = await sources.Get("city").InspectAsync(_layer, Ct);

        Assert.Equal(OtherSystems.Zone, facts.Crs);
        Assert.Empty(facts.Warnings);
        Assert.True(proxy.SystemsAsked > 0);
    }

    [Theory]
    [InlineData("'ACME'", "7", ", which is \"ACME:7\" and not an EPSG code.")]
    [InlineData("'ACME'", "5254", ", which is \"ACME:5254\" and not an EPSG code.", false)]
    [InlineData("'EPSG'", "5255", ", which spatial_ref_sys gives as EPSG:5255, not as EPSG:5254.")]
    [InlineData("'epsg'", "5255", ", which spatial_ref_sys gives as EPSG:5255, not as EPSG:5254.")]
    [InlineData("' EPSG  '", "5255", ", which spatial_ref_sys gives as EPSG:5255, not as EPSG:5254.")]
    [InlineData("''", "5254", ", and spatial_ref_sys does not give it an EPSG code.")]
    [InlineData("'  '", "5254", ", and spatial_ref_sys does not give it an EPSG code.")]
    [InlineData("NULL", "5254", ", and spatial_ref_sys does not give it an EPSG code.")]
    [InlineData("'EPSG'", "NULL", ", and spatial_ref_sys does not give it an EPSG code.")]
    [InlineData("'ACME'", "NULL", ", and spatial_ref_sys does not give it an EPSG code.")]
    public async Task Another_authority_or_number_is_refused(
        string authority,
        string number,
        string reason,
        bool declared = true
    )
    {
        await CreateAsync(Row(authority, number), declared: declared);
        using var proxy = Proxy();

        Assert.Equal($"{Table} has SRID 5254{reason}{_advice}", await RefusedAsync(proxy.ConnectionString, 5254));
    }

    /// <summary>Whoever may write into the table chooses the name. It must not fill a log, forge a line or turn the text.</summary>
    [Fact]
    public async Task The_name_of_an_authority_is_shortened_and_has_visible_signs_only()
    {
        await CreateAsync(Row(@"E'A\n\r\t\x1b[31m\u0085\u2028\u202e' || repeat('Z', 200)", "5254"));
        using var proxy = Proxy();

        var text = await RefusedAsync(proxy.ConnectionString, 5254);

        Assert.StartsWith($"{Table} has SRID 5254, which is \"", text, StringComparison.Ordinal);
        Assert.EndsWith($":5254\" and not an EPSG code.{_advice}", text, StringComparison.Ordinal);
        Assert.DoesNotContain(text.Select(char.GetUnicodeCategory), kind =>
            kind is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
        );
        Assert.InRange(text.Count(c => c == 'Z'), 0, 40);
    }

    /// <summary>The layer is offered with a warning, and the connection is good for the next statements.</summary>
    [Theory]
    [InlineData(
        NoRow,
        $"spatial_ref_sys has no row for 5254. The server takes it as EPSG:5254. {Risk} Compare one known place with a base map."
    )]
    [InlineData(
        NoRight,
        $"the user of the connection may not read spatial_ref_sys. The server takes 5254 as EPSG:5254. {Risk} To have it checked, grant SELECT on public.spatial_ref_sys to that user and restart the server."
    )]
    [InlineData(
        NoTable,
        $"there is no spatial_ref_sys in schema public. The server takes 5254 as EPSG:5254. {Risk} Restore spatial_ref_sys and restart the server."
    )]
    public async Task An_SRID_that_cannot_be_checked_is_a_warning(string systems, string reason)
    {
        await CreateAsync(systems);
        using var proxy = Proxy();
        await using var sources = Sources(proxy.ConnectionString);
        var source = sources.Get("city");

        for (var round = 0; round < 2; round++)
        {
            var facts = await source.InspectAsync(_layer, Ct);
            var answer = await Layers.ReadAsync(source, [Layers.Query(_layer, facts, Layers.Everything)], ct: Ct);

            Assert.Equal(OtherSystems.Zone, facts.Crs);
            Assert.Equal([1], answer.Ids());
            var warning = Assert.Single(facts.Warnings);
            // The schema of PostGIS may stand in quotes.
            var plain = warning.Replace("\"public\"", "public", StringComparison.Ordinal);
            Assert.Equal($"The SRID of {Table} is not checked: {reason}", plain);
            Assert.Equal("SridNotChecked", InspectionWarnings.KindOf(warning).ToString());
        }

        Assert.True(proxy.SystemsAsked > 1);
    }

    /// <summary>Its place in the log is directly after the writers of the schema.</summary>
    [Fact]
    public void The_kind_of_the_warning_comes_second() =>
        Assert.Equal(["SchemaWriters", "SridNotChecked"], Enum.GetNames<InspectionWarning>().Take(2));

    /// <summary>The systems of all versions so far, and a number that the document chose for a table without one.</summary>
    [Theory]
    [InlineData(3857, null)]
    [InlineData(4326, null)]
    [InlineData(0, 5254)]
    public async Task Nobody_asks_for_the_authority_of(int srid, int? chosen)
    {
        await CreateAsync(NoTable, srid);
        using var proxy = Proxy();
        await using var sources = Sources(proxy.ConnectionString);

        var facts = await sources.Get("city").InspectAsync(_layer with { Srid = chosen }, Ct);

        Assert.Equal($"EPSG:{chosen ?? srid}", facts.Crs.Id);
        Assert.Empty(facts.Warnings);
        Assert.Equal(0, proxy.SystemsAsked);
    }
}
