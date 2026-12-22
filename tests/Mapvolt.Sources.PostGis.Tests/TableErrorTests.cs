using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Whose error it is when an inspection fails. After one of the source nobody asks its other tables in this round, so
/// an error of one table must not look like that. The severity of PostgreSQL decides: a view can raise every code.
/// </summary>
public sealed class TableErrorTests : IAsyncLifetime
{
    private const string Point = "SELECT 'SRID=3857;POINT(1 1)'::geometry(Point, 3857) AS geom";
    private const string Files =
        "CREATE FOREIGN TABLE a (geom geometry(Point, 3857)) SERVER reader_tests_files OPTIONS";

    /// <summary>Immutable, so it fails when a statement is planned. An extent that takes too long is no error.</summary>
    private const string Fail = """
        CREATE FUNCTION fail(code text) RETURNS int LANGUAGE plpgsql IMMUTABLE AS $$ BEGIN
          RAISE EXCEPTION USING ERRCODE = code, MESSAGE = 'hunter2';
        END $$;
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => Surveys.CreateAsync();

    public ValueTask DisposeAsync() => Surveys.DropAsync();

    [Theory]
    [InlineData($"CREATE VIEW a AS {Point} FROM generate_series(1, 3) i WHERE 1 / (i - i) = 1", "22012")]
    [InlineData($"CREATE MATERIALIZED VIEW a AS {Point} WITH NO DATA", "55000")]
    [InlineData($"{Files} (filename '/hunter2')", "58P01")]
    [InlineData($"{Files} (program 'exit 3')", "38000")]
    [InlineData($"{Fail} CREATE VIEW a AS {Point} WHERE fail('P0001') = 0", "P0001")]
    // The codes of a lost or refused connection.
    [InlineData($"{Fail} CREATE VIEW a AS {Point} WHERE fail('08001') = 0", "08001")]
    [InlineData($"{Fail} CREATE VIEW a AS {Point} WHERE fail('28P01') = 0", "28P01")]
    [InlineData($"{Fail} CREATE VIEW a AS {Point} WHERE fail('3D000') = 0", "3D000")]
    [InlineData($"{Fail} CREATE VIEW a AS {Point} WHERE fail('53300') = 0", "53300")]
    [InlineData($"{Fail} CREATE VIEW a AS {Point} WHERE fail('57P01') = 0", "57P01")]
    [InlineData($"{Fail} CREATE VIEW a AS {Point} WHERE fail('XX000') = 0", "XX000")]
    public async Task An_error_of_one_table_is_busy_and_the_next_table_is_inspected(string sql, string state)
    {
        await Surveys.SqlAsync($"{sql}; CREATE TABLE b (geom geometry(Point, 3857));");
        await using var sources = ReaderDatabase.Sources();

        var error = await FailsAsync(sources, "a");

        Assert.Equal((ErrorKind.Busy, state, "ERROR"), Facts(error));
        Assert.Equal($"Source city, layer layer: {SourceErrorTests.OfTable(state)}", error.Message);
        Assert.Null(error.StaleLayer);
        Assert.Equal("EPSG:3857", (await sources.Get("city").InspectAsync(Layer("b"), Ct)).Crs.Id);
    }

    /// <summary>What PostgreSQL itself says when it refuses a connection. The code of the user depends on its settings.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_connection_that_PostgreSQL_refuses_is_an_error_of_the_source(bool isDatabase)
    {
        var text = Surveys.Connection(c =>
            (c.Database, c.Username) = isDatabase ? ("mapvolt_nowhere", c.Username) : (c.Database, "mapvolt_nobody")
        );
        await using var sources = ReaderDatabase.Sources(connection: text);

        var error = await FailsAsync(sources, "a");
        var (kind, state, severity) = Facts(error);

        Assert.Equal((ErrorKind.SourceUnavailable, "FATAL"), (kind, severity));
        Assert.StartsWith(isDatabase ? "3D000" : "28", state, StringComparison.Ordinal);
        Assert.Contains("the database does not accept the connection.", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Replayed, because the test cannot fill or restart the database.</summary>
    [Theory]
    [InlineData("53300")] // too many connections
    [InlineData("57P03")] // starting up
    public async Task A_refusal_that_only_a_full_or_starting_database_gives_is_an_error_of_the_source(string state)
    {
        using var proxy = new FaultProxy((_, sent) => sent == FaultProxy.Start ? state : null);
        await using var sources = ReaderDatabase.Sources(connection: proxy.ConnectionString());

        Assert.Equal((ErrorKind.SourceUnavailable, state, "FATAL"), Facts(await FailsAsync(sources, "a")));
    }

    /// <summary>A server that shuts down ends each session in this way.</summary>
    [Fact]
    public async Task A_session_that_the_database_ends_is_an_error_of_the_source()
    {
        await using var gate = await Gate.CloseAsync();
        await Surveys.SqlAsync($"CREATE VIEW a {Gate.View}");
        await using var sources = ReaderDatabase.Sources();
        var inspection = FailsAsync(sources, "a");
        await Gate.ReachedAsync(1, inspection);

        await Gate.EndOneConnectionAsync();

        Assert.Equal((ErrorKind.SourceUnavailable, "57P01", "FATAL"), Facts(await inspection));
    }

    [Fact]
    public async Task A_connection_that_breaks_during_a_statement_is_an_error_of_the_source()
    {
        await Surveys.SqlAsync("CREATE TABLE a (geom geometry(Point, 3857))");
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());
        proxy.FreezeWhenClientSends("\"survey_tests\".");
        await using var sources = ReaderDatabase.Sources(connection: proxy.ConnectionString);
        var inspection = FailsAsync(sources, "a");
        await proxy.Frozen.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        proxy.Dispose();

        Assert.Equal((ErrorKind.SourceUnavailable, null, null), Facts(await inspection));
    }

    [Fact]
    public async Task A_port_where_nobody_listens_is_an_error_of_the_source()
    {
        await using var sources = ReaderDatabase.Sources(connection: Surveys.Connection(c => c.Port = 1));

        Assert.Equal((ErrorKind.SourceUnavailable, null, null), Facts(await FailsAsync(sources, "a")));
    }

    /// <summary>A time limit is the only one of these errors after which the table may only have been too slow.</summary>
    [Fact]
    public async Task A_survey_says_not_checked_in_time_only_after_a_time_limit()
    {
        string[] codes = ["08001", "22012", "42P01", "53200", "57014", "P0001"];
        await Surveys.SqlAsync(
            Fail + string.Concat(codes.Select(c => $"CREATE VIEW \"{c}\" AS {Point} WHERE fail('{c}') = 0;"))
        );

        var survey = await Surveys.RunAsync();

        Assert.Equal(
            codes.Select(c =>
                c == "57014" ? $"{c}: TimedOut: It was not checked in time."
                : c == "42P01" ? $"{c}: Other: A function or foreign table behind it failed (error {c}): a name was"
                : $"{c}: Other: The database reported error {c} when the server read it."
            ),
            survey.Tables.Select(t => $"{t.Name}: {t.Problem?.Kind}: {t.Problem?.Text.Split(" not found")[0]}")
        );
    }

    private static LayerDefinition Layer(string table) => Layers.Layer($"{Surveys.Schema}.{table}");

    private static Task<MapvoltException> FailsAsync(PostGisSources sources, string table) =>
        Assert.ThrowsAsync<MapvoltException>(async () => await sources.Get("city").InspectAsync(Layer(table), Ct));

    /// <summary>The kind, and the code and the severity of PostgreSQL. The driver keeps them for the log.</summary>
    private static (ErrorKind, string?, string?) Facts(MapvoltException error)
    {
        Assert.NotNull(error.InnerException);
        var cause = error.GetBaseException() as PostgresException;
        return (error.Kind, cause?.SqlState, cause?.InvariantSeverity);
    }
}
