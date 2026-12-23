using Mapvolt.Core;
using Mapvolt.Projection;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Which error means what. Nothing is connected: the errors of the driver are made here.</summary>
public sealed class SourceErrorTests
{
    private static readonly SourceDefinition _city = new("city", "env:CITY_DB", GeometryEncoding.Twkb, 1.1);
    private static readonly PostGisLimits _limits = new() { Deadline = TimeSpan.FromSeconds(7) };

    private static async Task<MapvoltException> TranslateAsync(Exception error, QueryPurpose? purpose = null)
    {
        await using var database = new Database(_city, _ => "Host=db;Username=reader", _limits);
        return database.Translate(error, "roads", purpose);
    }

    private static PostgresException Postgres(string state, string severity = "ERROR", string? shown = null) =>
        new("secret detail", shown ?? severity, severity, state);

    /// <summary>The text for the log of an inspection, after the names of the source and the layer.</summary>
    internal static string OfTable(string state) =>
        $"the database reported error {state} when the server read its table. The PostgreSQL log has the message.";

    [Fact]
    public async Task A_statement_that_ran_out_of_time_is_busy_and_not_an_outage()
    {
        var error = await TranslateAsync(Postgres(PostgresErrorCodes.QueryCanceled));

        Assert.Equal(ErrorKind.Busy, error.Kind);
        Assert.Equal(
            "Source city, layer roads: the query on its table did not end within 7 s (limits.deadline) when the server "
                + "read it. Check the indexes of the table, or what the view does.",
            error.Message
        );
    }

    [Theory]
    [InlineData(PostgresErrorCodes.InvalidPassword)]
    [InlineData(PostgresErrorCodes.InvalidAuthorizationSpecification)]
    [InlineData(PostgresErrorCodes.InvalidCatalogName)]
    [InlineData(PostgresErrorCodes.TooManyConnections)]
    [InlineData(PostgresErrorCodes.CannotConnectNow)]
    [InlineData(PostgresErrorCodes.AdminShutdown)]
    public async Task A_database_that_refuses_the_login_is_unavailable(string state) =>
        Assert.Equal(ErrorKind.SourceUnavailable, (await TranslateAsync(Postgres(state, "FATAL"))).Kind);

    /// <summary>
    /// An error of PostgreSQL in an inspection belongs to the table, and one that ends the session to the source. The
    /// word that is shown follows <c>lc_messages</c>. The code decides nothing: that of a foreign server that is away
    /// looks like one of our own connection. A name in our own statement is gone when the table was just dropped.
    /// </summary>
    [Theory]
    [InlineData("ERROR", "HATA", ErrorKind.Busy)]
    [InlineData("FATAL", "ÖLÜMCÜL", ErrorKind.SourceUnavailable)]
    [InlineData("PANIC", "PANİK", ErrorKind.SourceUnavailable)]
    public async Task The_severity_tells_an_error_of_the_table_from_one_of_the_source(
        string severity,
        string shown,
        ErrorKind kind
    )
    {
        foreach (var state in new[] { "08001", "08006", "22012", "42P01", "57P01", "P0001" })
        {
            Assert.Equal((state, kind), (state, (await TranslateAsync(Postgres(state, severity, shown))).Kind));
        }
    }

    [Fact]
    public async Task A_row_that_is_too_large_keeps_its_kind_in_an_inspection() =>
        Assert.Equal(ErrorKind.LimitReached, (await TranslateAsync(Postgres("54000"))).Kind);

    /// <summary>Only an inspection has other tables to ask. A read keeps the kind that it has always had.</summary>
    [Theory]
    [InlineData(QueryPurpose.Map)]
    [InlineData(QueryPurpose.Features)]
    [InlineData(QueryPurpose.Count)]
    public async Task An_error_of_a_read_stays_unavailable_whatever_its_severity(QueryPurpose purpose)
    {
        foreach (var state in new[] { "08001", "22012", "42P01", "P0001" })
        {
            var error = await TranslateAsync(Postgres(state), purpose);
            Assert.Equal((state, ErrorKind.SourceUnavailable), (state, error.Kind));
            Assert.DoesNotContain("PostgreSQL log", error.Message, StringComparison.Ordinal); // a client reads it
        }

        var late = await TranslateAsync(Postgres("57014"), purpose);
        Assert.Contains(" the query did not end within 7 s. ", late.Message, StringComparison.Ordinal);
    }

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
        Assert.Contains("An address with :// is not supported", error.Message, StringComparison.Ordinal);
        string[] secrets = ["spyuser", "hunter2", "hidden", "6543", "Pasword"];
        Assert.All(secrets, secret => Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal));
    }

    /// <summary>A variable of the terminal in which a command is typed does not help, so the text says whose it is.</summary>
    [Theory]
    [InlineData("env:CITY_DB", "env:CITY_DB has no value in the environment of the server. Write it as ")]
    [InlineData("file:/run/city", "file:/run/city has no value. Write it as ")]
    public void A_connection_without_a_value_says_where_it_was_looked_for(string reference, string expected)
    {
        var error = Assert.Throws<MapvoltException>(() =>
            new PostGisSources(
                [new SourceDefinition("city", reference, GeometryEncoding.Twkb, 1.1)],
                _ => null,
                new ClosedFormProjection(),
                new PostGisLimits()
            )
        );

        Assert.StartsWith($"Source city: the connection {expected}", error.Message, StringComparison.Ordinal);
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
