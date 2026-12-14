using Mapvolt.Core;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Which error means what. Nothing is connected: the errors of the driver are made here.</summary>
public sealed class SourceErrorTests
{
    private static readonly SourceDefinition _city = new("city", "env:CITY_DB", GeometryEncoding.Twkb, 1.1);
    private static readonly PostGisLimits _limits = new() { Deadline = TimeSpan.FromSeconds(7) };

    private static async Task<MapvoltException> TranslateAsync(Exception error)
    {
        await using var database = new Database(_city, _ => "Host=db;Username=reader", _limits);
        return database.Translate(error, "roads");
    }

    private static PostgresException Postgres(string state) => new("secret detail", "ERROR", "ERROR", state);

    [Fact]
    public async Task A_statement_that_ran_out_of_time_is_busy_and_not_an_outage()
    {
        var error = await TranslateAsync(Postgres(PostgresErrorCodes.QueryCanceled));

        Assert.Equal(ErrorKind.Busy, error.Kind);
        Assert.Contains("did not end within 7 s", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.InvalidPassword)]
    [InlineData(PostgresErrorCodes.InvalidAuthorizationSpecification)]
    [InlineData(PostgresErrorCodes.InvalidCatalogName)]
    [InlineData(PostgresErrorCodes.TooManyConnections)]
    [InlineData(PostgresErrorCodes.CannotConnectNow)]
    [InlineData(PostgresErrorCodes.AdminShutdown)]
    public async Task A_database_that_refuses_the_login_is_unavailable(string state) =>
        Assert.Equal(ErrorKind.SourceUnavailable, (await TranslateAsync(Postgres(state))).Kind);

    /// <summary>The timeout of the driver comes later than that of PostgreSQL: the server went silent.</summary>
    [Fact]
    public async Task A_database_that_does_not_answer_is_unavailable()
    {
        Exception[] errors =
        [
            new NpgsqlException("secret", new System.Net.Sockets.SocketException(61)),
            new NpgsqlException("secret", new TimeoutException()),
            new TimeoutException(),
        ];
        foreach (var error in errors)
        {
            Assert.Equal(ErrorKind.SourceUnavailable, (await TranslateAsync(error)).Kind);
        }
    }

    [Theory]
    [InlineData("postgresql://spyuser:hunter2@hiddenhost:6543/hiddendb")]
    [InlineData("postgres://spyuser:hunter2@hiddenhost/hiddendb?sslmode=require")]
    [InlineData("Host=hiddenhost;Pasword=hunter2")]
    [InlineData("hiddenhost")]
    [InlineData(" ")]
    public void A_connection_text_that_cannot_be_read_shows_the_right_form_and_nothing_of_the_text(string text)
    {
        var error = Assert.Throws<MapvoltException>(() => ReaderDatabase.Sources(connection: text));

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Contains("env:CITY_DB", error.Message, StringComparison.Ordinal);
        Assert.Contains(
            "Host=...;Port=5432;Database=...;Username=...;Password=...",
            error.Message,
            StringComparison.Ordinal
        );
        Assert.Contains("postgresql:// is not supported", error.Message, StringComparison.Ordinal);
        string[] secrets = ["spyuser", "hunter2", "hidden", "6543", "Pasword"];
        Assert.All(secrets, secret => Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Counters_are_refused_until_they_exist()
    {
        await using var sources = ReaderDatabase.Sources(limits: _limits, connection: "Host=db;Username=reader");

        var error = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await sources.Get("city").PollAsync(null!, TestContext.Current.CancellationToken)
        );

        Assert.Contains("work package 9", error.Message, StringComparison.Ordinal);
    }
}
