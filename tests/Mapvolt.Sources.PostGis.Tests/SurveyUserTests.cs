using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A view runs code of the role that made it, with the rights of the user who reads it. So a survey, which reads every
/// view, refuses a user whose rights reach outside the database. These tests use the public method.
/// </summary>
public sealed class SurveyUserTests : IAsyncLifetime
{
    private const string Role = ForeignRole.Name;

    public ValueTask InitializeAsync() => Surveys.CreateAsync();

    public ValueTask DisposeAsync() => Surveys.DropAsync();

    private static Task<Survey> RunAsync(string? connection, string schema = Surveys.Schema) =>
        Surveys.RunAsync(new SurveyOptions(schema), connection, refusePowerful: true);

    /// <summary>
    /// The view tells a listener that it was read. After the refusal the first thing that the listener hears is the
    /// word of the test. Without the refusal it hears the view, so the view does work.
    /// </summary>
    [Fact]
    public async Task A_powerful_user_is_refused_before_any_table_is_read()
    {
        await Surveys.SqlAsync(
            """
            CREATE FUNCTION tell() RETURNS int LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_notify('survey_tests', 'read'); RETURN 0; END $$;
            CREATE VIEW a AS SELECT 'SRID=3857;POINT(1 1)'::geometry(Point, 3857) AS geom WHERE tell() = 0;
            """
        );
        var heard = new List<string>();
        await using var listener = await RawConnection.OpenAsync(null);
        listener.Notification += (_, news) => heard.Add(news.Payload);
        await using var listen = new NpgsqlCommand("LISTEN survey_tests", listener);
        await listen.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

        await Surveys.StopsAsync(SurveyStop.PowerfulUser, RunAsync(null));
        await ReaderDatabase.RunAsync("NOTIFY survey_tests, 'refused'");
        await HearAsync();
        Assert.Equal("refused", Assert.Single(heard));

        Assert.Equal(["a geom: 3857 Point"], Surveys.Lines(await Surveys.RunAsync()));
        await HearAsync();
        Assert.Equal("read", heard[1]);

        async Task HearAsync() =>
            Assert.True(await listener.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// The code of a view can go back to the user of the session. And the reason comes before that of a wrong schema,
    /// so that nobody repairs the name first and is refused then.
    /// </summary>
    [Theory]
    [InlineData(Surveys.Schema)]
    [InlineData("survey_nowhere")]
    public async Task A_superuser_that_changed_to_a_weak_role_is_refused(string schema)
    {
        var connection = Surveys.Connection(text => text.Options = $"-c role={RightsSchema.Reader}");

        await Surveys.StopsAsync(SurveyStop.PowerfulUser, RunAsync(connection, schema));
    }

    [Fact]
    public async Task A_plain_login_is_accepted_and_has_no_wide_rights()
    {
        await Surveys.SqlAsync("CREATE TABLE a (geom geometry(Point, 3857));");
        await using var role = await ForeignRole.CreateAsync("UTC");

        var survey = await RunAsync(role.Connection);

        Assert.Equal(["a geom: NoRight"], Surveys.Lines(survey));
        Assert.False(survey.WideRights);
    }

    /// <summary>Such rights must not appear on a server that is shared, not even for a moment. That of CI is thrown away.</summary>
    private static Task<ForeignRole> CreateWithRightsAsync(string rights)
    {
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true",
            "This test gives a role strong rights, so it runs only on the database server of CI."
        );
        return ForeignRole.CreateAsync("UTC", rights);
    }

    /// <summary>A member that does not inherit counts as well: it can change to the role.</summary>
    [Theory]
    [InlineData($"DO $$ BEGIN EXECUTE format('GRANT %I TO {Role}', current_user); END $$;")]
    [InlineData($"ALTER ROLE {Role} REPLICATION;")]
    [InlineData($"GRANT pg_execute_server_program TO {Role};")]
    [InlineData($"GRANT pg_read_server_files TO {Role};")]
    [InlineData($"ALTER ROLE {Role} NOINHERIT; GRANT pg_write_server_files TO {Role};")]
    public async Task Every_powerful_role_counts_also_as_a_member(string rights)
    {
        await using var role = await CreateWithRightsAsync(rights);

        await Surveys.StopsAsync(SurveyStop.PowerfulUser, RunAsync(role.Connection));
    }

    [Theory]
    [InlineData($"ALTER ROLE {Role} BYPASSRLS;")]
    [InlineData($"GRANT pg_read_all_data TO {Role};")]
    [InlineData($"GRANT pg_maintain TO {Role};")]
    public async Task Wide_rights_are_told_and_not_refused(string rights)
    {
        await using var role = await CreateWithRightsAsync(rights);

        Assert.True((await RunAsync(role.Connection)).WideRights);
    }
}
