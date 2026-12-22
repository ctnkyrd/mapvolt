namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>A survey takes time. What ran out of it, or went away meanwhile, is a line of the result like any other.</summary>
public sealed class SurveyTimeTests : IAsyncLifetime
{
    private const string Schema = Surveys.Schema;
    private const string Good = "(geom geometry(Point, 3857));";

    public ValueTask InitializeAsync() => Surveys.CreateAsync();

    public ValueTask DisposeAsync() => Surveys.DropAsync();

    /// <summary>
    /// The first view stops while its extent is read, the second while its SRID is looked for. The third goes on in the
    /// database after the cancel, and its connection is not free yet.
    /// </summary>
    [Fact]
    public async Task A_slow_view_ends_at_its_limit_and_the_others_go_on()
    {
        await using var gate = await Gate.CloseAsync();
        await Surveys.SqlAsync(
            $"""
            CREATE FUNCTION stubborn() RETURNS int LANGUAGE plpgsql AS $$
              BEGIN PERFORM pg_sleep(30); EXCEPTION WHEN query_canceled THEN PERFORM pg_sleep(4); RETURN 0; END $$;
            CREATE VIEW a {Gate.View}
            CREATE VIEW b AS SELECT ST_SetSRID(ST_MakePoint(1, 1), 3857) AS geom {Gate.Condition};
            CREATE VIEW c AS SELECT 'SRID=3857;POINT(1 1)'::geometry(Point, 3857) AS geom WHERE stubborn() = 0;
            CREATE TABLE d {Good} CREATE TABLE e {Good}
            """
        );

        var options = new SurveyOptions(Schema) { Parallel = 2, TableTime = TimeSpan.FromSeconds(3) };

        Assert.Equal(
            ["a geom: TimedOut", "b geom: TimedOut", "c geom: TimedOut", "d geom: 3857 Point", "e geom: 3857 Point"],
            Surveys.Lines(await Surveys.RunAsync(options))
        );
    }

    /// <summary>
    /// The declared type says all that a layer needs. So a view whose rows take longer than the 10 s of a statement is
    /// a layer without an extent, as at the start of the server.
    /// </summary>
    [Fact]
    public async Task A_slow_view_with_a_declared_srid_is_a_layer_without_an_extent()
    {
        await using var gate = await Gate.CloseAsync();
        await Surveys.SqlAsync($"CREATE VIEW a {Gate.View}");

        var survey = await Surveys.RunAsync();

        Assert.Equal(["a geom: 3857 Point"], Surveys.Lines(survey));
        Assert.Null(survey.Tables[0].Facts!.Extent);
    }

    /// <summary>
    /// Every listed table counts, also one whose name is refused, and all of them when the user may read none. The
    /// calls come one at a time: each one here takes a moment, so that two at once would meet.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Progress_starts_at_zero_and_counts_every_table(bool mayRead)
    {
        await Surveys.SqlAsync(
            string.Concat("abcdefgh".Select(name => $"CREATE TABLE {name} {Good}"))
                + $"CREATE TABLE \"i.j\" {Good} CREATE TABLE k (id int);"
        );
        var connection = Surveys.Connection(text => text.Options = mayRead ? "" : $"-c role={RightsSchema.Reader}");
        var calls = new List<(int, int)>();
        var (inside, met) = (0, false);
        void Progress(int done, int total)
        {
            met |= Interlocked.Increment(ref inside) != 1;
            Thread.Sleep(5);
            calls.Add((done, total));
            Interlocked.Decrement(ref inside);
        }

        await Surveys.StopsAsync(
            SurveyStop.NoSchema,
            Surveys.RunAsync(new SurveyOptions("survey_nowhere"), connection, progress: Progress)
        );
        Assert.Empty(calls);

        await Surveys.RunAsync(connection: connection, progress: Progress);

        Assert.False(met);
        Assert.Equal(Enumerable.Range(0, 10).Select(done => (done, 9)), calls);
    }

    [Fact]
    public async Task The_total_time_marks_the_rest_as_not_checked()
    {
        await using var gate = await Gate.CloseAsync();
        await Surveys.SqlAsync($"CREATE TABLE a {Good} CREATE VIEW b {Gate.View} CREATE TABLE c {Good}");

        var options = new SurveyOptions(Schema) { Parallel = 1, TotalTime = TimeSpan.FromSeconds(4) };

        Assert.Equal(
            ["a geom: 3857 Point", "b geom: TimedOut", "c geom: TimedOut"],
            Surveys.Lines(await Surveys.RunAsync(options))
        );
    }

    [Fact]
    public async Task A_table_that_is_dropped_after_the_listing_is_a_problem_and_the_others_go_on()
    {
        await using var gate = await Gate.CloseAsync();
        await Surveys.SqlAsync($"CREATE VIEW a {Gate.View} CREATE TABLE b {Good} CREATE TABLE c {Good}");
        var survey = Surveys.RunAsync(new SurveyOptions(Schema) { Parallel = 1 });
        await Gate.ReachedAsync(1, survey);

        await Surveys.SqlAsync("DROP TABLE b");
        await gate.DisposeAsync();

        Assert.Equal(["a geom: 3857 Point", "b geom: Other", "c geom: 3857 Point"], Surveys.Lines(await survey));
    }

    /// <summary>
    /// Four statements wait at the gate, for the extent or for the SRID. One loses its connection, and four wait
    /// again: it has a second try, and what that finds counts, also a problem.
    /// </summary>
    [Theory]
    [InlineData("'SRID=3857;POINT(1 1)'::geometry(Point, 3857)", "3857 Point")]
    [InlineData("ST_SetSRID(ST_MakePoint(1, 1), 5254)", "OtherSrid 5254")]
    public async Task A_connection_that_the_database_ends_costs_no_table(string shape, string expected)
    {
        await using var gate = await Gate.CloseAsync();
        await Surveys.SqlAsync(
            string.Concat("abcde".Select(name => $"CREATE VIEW {name} AS SELECT {shape} AS geom {Gate.Condition};"))
        );
        var survey = Surveys.RunAsync();
        await Gate.ReachedAsync(4, survey);

        await Gate.EndOneConnectionAsync();
        await Gate.ReachedAsync(4, survey);
        await gate.DisposeAsync();

        Assert.Equal("abcde".Select(name => $"{name} geom: {expected}"), Surveys.Lines(await survey));
    }

    private const string Fail = """
        CREATE FUNCTION fail(code text) RETURNS int LANGUAGE plpgsql AS $$ BEGIN
          RAISE EXCEPTION USING ERRCODE = code, MESSAGE = chr(27) || '[31m' || chr(10) || 'mapvolt: hunter2';
        END $$;
        """;

    private static string Failing(string name, string condition) =>
        $"CREATE VIEW \"{name}\" AS SELECT 'SRID=3857;POINT(1 1)'::geometry(Point, 3857) AS geom WHERE {condition};";

    /// <summary>
    /// Any role can raise the codes that mean a lost connection, with any message, and a view can end its own
    /// connection. That is a problem of this view alone, and its message goes nowhere. Only these two are covered: a
    /// view can still end other sessions of the same user, and that is accepted.
    /// </summary>
    [Fact]
    public async Task A_view_cannot_stop_the_survey()
    {
        var codes = "08006 08P01 28000 28P01 3D000 53300 57P01 57P02 57P03 XX000".Split(' ');
        await Surveys.SqlAsync(
            Fail
                + string.Concat(codes.Select(code => Failing(code, $"fail('{code}') = 0")))
                + Failing("ends", "pg_terminate_backend(pg_backend_pid())")
                + $"CREATE TABLE good {Good}"
        );

        var survey = await Surveys.RunAsync();

        Assert.Equal(
            codes.Append("ends").Select(name => $"{name} geom: Other").Append("good geom: 3857 Point"),
            Surveys.Lines(survey)
        );
        foreach (var table in survey.Tables.Where(t => t.Problem is not null))
        {
            Assert.DoesNotContain("hunter2", table.Problem!.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(table.Problem.Text, char.IsControl);
            Assert.Contains(table.Name == "ends" ? "57P01" : table.Name, table.Problem.Text, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Three views hold three of the four places until their time is over. The look for a new connection and the second
    /// try need only the place of the view that failed, and a wait for a place is never a lost connection.
    /// </summary>
    [Fact]
    public async Task A_view_that_fails_while_others_hold_their_places_stops_nothing()
    {
        await using var gate = await Gate.CloseAsync();
        await Surveys.SqlAsync(
            $"{Fail} CREATE VIEW a {Gate.View} CREATE VIEW b {Gate.View} CREATE VIEW c {Gate.View} CREATE TABLE e {Good}"
                + Failing("d", "fail('08006') = 0")
        );

        var survey = await Surveys.RunAsync(new SurveyOptions(Schema) { TableTime = TimeSpan.FromSeconds(3) });

        Assert.Equal(
            ["a geom: TimedOut", "b geom: TimedOut", "c geom: TimedOut", "d geom: Other", "e geom: 3857 Point"],
            Surveys.Lines(survey)
        );
    }
}
