using System.Security.Cryptography;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>A survey that gives no result: its reason, the error of the driver, and nothing stays open.</summary>
public sealed class SurveyStopTests : IAsyncLifetime
{
    public ValueTask InitializeAsync() => Surveys.CreateAsync();

    public ValueTask DisposeAsync() => Surveys.DropAsync();

    /// <summary>
    /// One table is checked, four statements wait in the database, and one table is left. Then the network is cut, also
    /// for new connections, or the user stops the survey. The gate stays closed, so no statement ends by itself.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_lost_connection_or_a_user_stops_the_survey_and_every_connection_is_given_back(bool lost)
    {
        await using var gate = await Gate.CloseAsync();
        await Surveys.SqlAsync(
            "CREATE TABLE a (geom geometry(Point, 3857));"
                + string.Concat("bcdef".Select(name => $"CREATE VIEW {name} {Gate.View}"))
        );
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var survey = Surveys.RunAsync(connection: proxy.ConnectionString, ct: stop.Token);
        await Gate.ReachedAsync(4, survey);

        if (lost)
        {
            proxy.Dispose();
            var error = await Surveys.StopsAsync(SurveyStop.ConnectionLost, survey);
            Assert.Equal((1, 6), (error.Done, error.Total));
            Assert.True(error.InnerException is NpgsqlException or IOException, $"{error.InnerException}");
        }
        else
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => survey);
        }

        await Surveys.AllClosedAsync(proxy);
    }

    /// <summary>Before the first check nothing is lost yet: the reader has to look at the address.</summary>
    [Fact]
    public async Task A_connection_that_ends_during_the_listing_is_no_answer()
    {
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        proxy.FreezeWhenClientSends("BEGIN READ ONLY");
        var survey = Surveys.RunAsync(connection: proxy.ConnectionString);
        await proxy.Frozen.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

        proxy.Dispose();

        await Surveys.StopsAsync(SurveyStop.NoAnswer, survey);
    }

    /// <summary>The error of the driver is there for a second line of the command.</summary>
    [Theory]
    [InlineData("Port", "1", SurveyStop.NoAnswer, "")]
    [InlineData("Database", "survey_nowhere", SurveyStop.NoDatabase, PostgresErrorCodes.InvalidCatalogName)]
    [InlineData("Username", "survey_nobody", SurveyStop.LoginRefused, "28")]
    public async Task Without_a_connection_the_reason_is_named(
        string key,
        string value,
        SurveyStop reason,
        string state
    )
    {
        var survey = Surveys.RunAsync(connection: Surveys.Connection(text => text[key] = value));

        var error = await Surveys.StopsAsync(reason, survey);

        Assert.StartsWith(state, Assert.IsAssignableFrom<NpgsqlException>(error.InnerException).SqlState ?? "");
    }

    /// <summary>The driver reports these faults with errors of .NET: one at once, one when it connects.</summary>
    [Theory]
    [InlineData("Target Session Attributes=primary", typeof(NotSupportedException))]
    [InlineData("SSL Mode=Require;SSL Negotiation=Direct;SSL Certificate=", typeof(CryptographicException))]
    public async Task A_setting_that_the_driver_cannot_use_is_a_failed_connection(string setting, Type inner)
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "no certificate", TestContext.Current.CancellationToken);
            var connection = $"{TestDatabase.ConnectionString()};{setting}{(setting.EndsWith('=') ? file : "")}";

            var error = await Surveys.StopsAsync(SurveyStop.ConnectionFailed, Surveys.RunAsync(connection: connection));

            Assert.IsAssignableFrom(inner, error.InnerException);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pooler_that_refuses_or_drops_the_settings_is_named(bool strict)
    {
        using var pooler = new PoolerProxy(TestDatabase.ConnectionString(), strict);

        await Surveys.StopsAsync(SurveyStop.Pooler, Surveys.RunAsync(connection: pooler.ConnectionString));
    }

    /// <summary>The text can hold a password, so the error must not repeat a part of it.</summary>
    [Theory]
    [InlineData("", SurveyStop.NoValue)]
    [InlineData("  ", SurveyStop.NoValue)]
    [InlineData("postgresql://reader:hunter2@db/city", SurveyStop.NotAConnection)]
    [InlineData("Host=db;Pasword=hunter2", SurveyStop.NotAConnection)]
    public async Task A_text_that_is_no_connection_is_named_and_not_shown(string text, SurveyStop reason)
    {
        var error = await Surveys.StopsAsync(reason, Surveys.RunAsync(connection: text));

        Assert.DoesNotContain("hunter2", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("pasword", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A schema is asked for with its exact name, and an empty name does not mean all schemas.</summary>
    [Theory]
    [InlineData("SURVEY_TESTS")]
    [InlineData("survey_test_")]
    [InlineData("\"survey_tests\"")]
    [InlineData("survey_tests' OR 'a' = 'a")]
    [InlineData("")]
    public async Task A_schema_that_does_not_exist_is_named_and_an_empty_one_is_no_error(string schema)
    {
        var empty = await Surveys.RunAsync();

        Assert.Equal((0, 0), (empty.Tables.Length, empty.WithoutGeometry));
        await Surveys.StopsAsync(SurveyStop.NoSchema, Surveys.RunAsync(new SurveyOptions(schema)));
    }

    /// <summary>The database postgres exists in every new cluster, and normally nobody has put PostGIS there.</summary>
    [Fact]
    public async Task A_database_without_PostGIS_is_named()
    {
        var connection = Surveys.Connection(text => text.Database = "postgres");
        await using var source = NpgsqlDataSource.Create(connection);
        await using var command = source.CreateCommand("SELECT count(*) FROM pg_type WHERE typname = 'geometry'");
        var types = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        Assert.SkipUnless(types is 0L, "The database postgres of this cluster has PostGIS.");

        await Surveys.StopsAsync(SurveyStop.NoPostGis, Surveys.RunAsync(new SurveyOptions(), connection));
    }
}
