using Mapvolt.Core;
using Mapvolt.Projection;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Errors that the test database cannot be asked for: <see cref="FaultProxy"/> gives them at a known statement. A table
/// is known there by its name in quotes, as each statement about its rows has it.
/// </summary>
public sealed class SurveyFaultTests : IAsyncLifetime
{
    private const string Tables = "CREATE TABLE a (g geometry(Point, 3857)); CREATE TABLE b (g geometry(Point, 3857));";
    private const string Lost = "28000"; // it can mean a lost connection, but the driver keeps the connection
    private bool _isLost;

    public ValueTask InitializeAsync() => Surveys.CreateAsync();

    public ValueTask DisposeAsync() => Surveys.DropAsync();

    [Theory]
    [InlineData(FaultProxy.Start, "53300", SurveyStop.TooManyConnections)]
    [InlineData(FaultProxy.Start, "57P03", SurveyStop.ConnectionFailed)]
    [InlineData(FaultProxy.Start, "53200", SurveyStop.ConnectionFailed)]
    [InlineData("pg_has_role", "57014", SurveyStop.ListingTooSlow)]
    [InlineData("pg_has_role", "57P01", SurveyStop.ConnectionFailed)]
    [InlineData("WITH RECURSIVE", "57014", SurveyStop.ListingTooSlow)]
    [InlineData("WITH RECURSIVE", "53200", SurveyStop.ListingFailed)]
    public async Task An_error_before_the_first_table_is_named(string statement, string state, SurveyStop reason)
    {
        using var proxy = new FaultProxy((_, sent) => Has(sent, statement) ? state : null);

        var error = await Surveys.StopsAsync(reason, RunAsync(proxy));

        Assert.Equal(state, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    /// <summary>Somebody did answer, so the advice to look at the address would be wrong.</summary>
    [Fact]
    public async Task A_refused_handshake_of_TLS_is_a_failed_connection()
    {
        using var proxy = new FaultProxy((_, _) => null);
        var connection = proxy.ConnectionString(SslMode.Require);

        await Surveys.StopsAsync(SurveyStop.ConnectionFailed, Surveys.RunAsync(connection: connection));
    }

    /// <summary>The database never answers the listing. The survey does not wait for the limits of the driver.</summary>
    [Fact]
    public async Task The_total_time_ends_the_listing()
    {
        using var proxy = new FaultProxy((_, sent) => Has(sent, "pg_has_role") ? FaultProxy.Held : null);
        var options = new SurveyOptions(Surveys.Schema) { TotalTime = TimeSpan.FromMilliseconds(500) };

        await Surveys.StopsAsync(SurveyStop.ListingTooSlow, RunAsync(proxy, options));
    }

    [Theory]
    [InlineData("53300", SurveyStop.TooManyConnections)]
    [InlineData("57P03", SurveyStop.ConnectionLost)]
    public async Task A_new_connection_that_is_refused_stops_the_survey(string state, SurveyStop reason)
    {
        await Surveys.SqlAsync(Tables);
        using var proxy = new FaultProxy((_, sent) => Loses("\"b\"", sent) ?? (IsNew(sent) ? state : null));

        var error = await Surveys.StopsAsync(reason, RunAsync(proxy));

        Assert.Equal((1, 2), (error.Done, error.Total));
        Assert.Equal(state, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    /// <summary>The first connection is bad for good, but the driver does not see it and would take it again.</summary>
    [Fact]
    public async Task The_second_try_has_a_new_connection()
    {
        await Surveys.SqlAsync(Tables);
        using var proxy = new FaultProxy(
            (connection, sent) => connection == 1 ? Loses("\"survey_tests\".", sent) : null
        );

        Assert.Equal(["a g: 3857 Point", "b g: 3857 Point"], Surveys.Lines(await RunAsync(proxy)));
    }

    /// <summary>Each column fails once and would pass after that. The first uses up the second try of the table.</summary>
    [Fact]
    public async Task A_table_has_one_second_try_for_all_its_columns()
    {
        await Surveys.SqlAsync(
            "CREATE TABLE a (one geometry, two geometry); INSERT INTO a VALUES ('SRID=5254;POINT(1 1)', 'SRID=3857;POINT(1 1)');"
        );
        var left = new List<string> { "\"one\"", "\"two\"" };
        using var proxy = new FaultProxy((_, sent) => left.RemoveAll(name => Has(sent, name)) > 0 ? Lost : null);

        Assert.Equal(["a two: Other, also one"], Surveys.Lines(await RunAsync(proxy)));
    }

    /// <summary>
    /// The remote table of a foreign table is missing for the first column. A new connection would not help, and after
    /// a lost connection the second column would not be looked at.
    /// </summary>
    [Fact]
    public async Task A_missing_name_is_no_lost_connection()
    {
        await Surveys.SqlAsync(
            "CREATE FOREIGN TABLE a (one geometry, two geometry(Point, 3857)) SERVER reader_tests_files OPTIONS (filename '/dev/null');"
        );
        using var proxy = new FaultProxy((_, sent) => Has(sent, "\"one\"") ? "42P01" : null);

        Assert.Equal(["a two: 3857 Point, also one"], Surveys.Lines(await RunAsync(proxy)));
    }

    /// <summary>The time of the first table ends while its new connection waits for an answer.</summary>
    [Fact]
    public async Task A_new_connection_that_does_not_come_in_time_stops_nothing()
    {
        await Surveys.SqlAsync(Tables);
        using var proxy = new FaultProxy((_, sent) => Loses("\"a\"", sent) ?? (IsNew(sent) ? FaultProxy.Held : null));
        var options = new SurveyOptions(Surveys.Schema) { Parallel = 1, TableTime = TimeSpan.FromSeconds(3) };

        Assert.Equal(["a g: TimedOut", "b g: 3857 Point"], Surveys.Lines(await RunAsync(proxy, options)));
    }

    /// <summary>Two checks at once, and one of them waits in vain for the only place. Which one does not matter.</summary>
    [Fact]
    public async Task A_table_that_gets_no_place_was_not_checked_in_time()
    {
        await Surveys.SqlAsync(Tables);
        using var proxy = new FaultProxy((_, sent) => Has(sent, "\"survey_tests\".") ? FaultProxy.Held : null);
        await using var source = WithOnePlace(proxy);

        var lines = Surveys.Lines(await RunAsync(source, proxy, parallel: 2));

        Assert.Equal(["g: 3857 Point", "g: TimedOut"], lines.Select(line => line[2..]).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// The test waits for the only place before the first table fails, so it gets it before the look for a new
    /// connection does. That no place is free says nothing about the database.
    /// </summary>
    [Fact]
    public async Task No_place_for_a_new_connection_stops_nothing()
    {
        await Surveys.SqlAsync(Tables);
        (FaultProxy? proxy, PostGisSource? source, var holder) = (null, null, Task.CompletedTask);
        using var first = proxy = new FaultProxy(
            (_, sent) =>
            {
                holder = !_isLost && Has(sent, "\"a\"") ? HoldAsync() : holder;
                return Loses("\"a\"", sent);
            }
        );
        await using var second = source = WithOnePlace(proxy);

        Assert.Equal(["a g: Other", "b g: 3857 Point"], Surveys.Lines(await RunAsync(source, proxy, parallel: 1)));
        await holder;

        async Task HoldAsync()
        {
            await using var lease = await source!.Database.OpenAsync(TestContext.Current.CancellationToken);
            await proxy!.Released;
        }
    }

    private static bool Has(string sent, string text) => sent.Contains(text, StringComparison.Ordinal);

    /// <summary>Every statement with this text fails like one on a lost connection.</summary>
    private string? Loses(string text, string sent)
    {
        _isLost |= Has(sent, text);
        return Has(sent, text) ? Lost : null;
    }

    private bool IsNew(string sent) => _isLost && sent == FaultProxy.Start;

    /// <summary>One table after the other.</summary>
    private static Task<Survey> RunAsync(FaultProxy proxy, SurveyOptions? options = null) =>
        Surveys.RunAsync(
            options ?? new SurveyOptions(Surveys.Schema) { Parallel = 1 },
            proxy.ConnectionString(),
            progress: proxy.OnProgress
        );

    /// <summary>The public method has a place for each check, and waits 10 s for one instead of 2.</summary>
    private static PostGisSource WithOnePlace(FaultProxy proxy) =>
        new(
            new SourceDefinition("city", "env:CITY_DB", GeometryEncoding.Twkb, 1.1),
            _ => proxy.ConnectionString(),
            new ClosedFormProjection(),
            new PostGisLimits { MaxConnections = 1, Deadline = TimeSpan.FromSeconds(2) }
        );

    private static Task<Survey> RunAsync(PostGisSource source, FaultProxy proxy, int parallel) =>
        new SurveyRun(source, new SurveyOptions(Surveys.Schema) { Parallel = parallel }, proxy.OnProgress).RunAsync(
            refusePowerful: false,
            TestContext.Current.CancellationToken
        );
}
