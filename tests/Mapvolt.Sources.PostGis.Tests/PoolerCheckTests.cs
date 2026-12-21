using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;
using NpgsqlTypes;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A connection pooler such as PgBouncer refuses the start options of the reader, or drops them without a word. Then
/// the time limit, read only and the text of values are gone. Every new physical connection checks that they hold.
/// </summary>
public sealed class PoolerCheckTests
{
    private const string Lost = "default_transaction_read_only, IntervalStyle, search_path, statement_timeout";

    private static readonly SourceDefinition _city = new("city", "env:CITY_DB", GeometryEncoding.Twkb, 1.1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Text(string where) =>
        $"{where}: the database did not accept the settings of this server, such as its time limit. This happens "
        + "behind a connection pooler like PgBouncer. Ask the operator to connect to PostgreSQL directly; Mapvolt "
        + "keeps its own pool.";

    private static async Task<string?> CheckAsync(NpgsqlConnection connection, string deadline)
    {
        await using var command = new NpgsqlCommand(Database.SettingsCheck, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = deadline, NpgsqlDbType = NpgsqlDbType.Text });
        return await command.ExecuteScalarAsync(Ct) as string;
    }

    [Fact]
    public async Task The_check_names_what_a_connection_without_our_options_lacks()
    {
        await using var connection = new NpgsqlConnection(TestDatabase.ConnectionString());
        await connection.OpenAsync(Ct);

        Assert.Equal(Lost, await CheckAsync(connection, "30000"));
    }

    /// <summary>The pool resets a connection that goes back: a SET of a session does not outlive it.</summary>
    [Fact]
    public async Task With_our_options_the_check_is_silent_also_after_a_reset_and_a_new_pool()
    {
        var limits = new PostGisLimits { MaxConnections = 1 };
        var deadline = ((long)limits.Deadline.TotalMilliseconds).ToString(
            System.Globalization.CultureInfo.InvariantCulture
        );
        await using var database = new Database(_city, _ => TestDatabase.ConnectionString(), limits);

        await using (var lease = await database.OpenAsync(Ct))
        {
            Assert.Null(await CheckAsync(lease.Connection, deadline));
            await using var set = new NpgsqlCommand(
                "SET statement_timeout = 0; SET IntervalStyle = postgres",
                lease.Connection
            );
            await set.ExecuteNonQueryAsync(Ct);
        }

        await using (var lease = await database.OpenAsync(Ct))
        {
            Assert.Null(await CheckAsync(lease.Connection, deadline));
            NpgsqlConnection.ClearPool(lease.Connection);
        }

        await using (var lease = await database.OpenAsync(Ct))
        {
            Assert.Null(await CheckAsync(lease.Connection, deadline));
        }
    }

    /// <summary>
    /// The lost names are for the log only. With one connection the second try gets the same answer, so the first gave
    /// its place back: in our pool and in that of the driver.
    /// </summary>
    [Fact]
    public async Task Behind_a_pooler_that_drops_the_options_no_connection_is_used()
    {
        TestDatabase.ConnectionString();
        using var pooler = new PoolerProxy(TestDatabase.ConnectionString(), strict: false);
        await using var database = new Database(
            _city,
            _ => pooler.ConnectionString,
            new PostGisLimits { MaxConnections = 1 }
        );

        for (var i = 0; i < 2; i++)
        {
            var error = await Assert.ThrowsAsync<MapvoltException>(async () => await database.OpenAsync(Ct));

            Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
            Assert.Equal(Text("Source city"), error.Message);
            Assert.Contains(Lost, error.InnerException?.Message, StringComparison.Ordinal);
        }

        Assert.Equal(2, pooler.Accepted);
    }

    [Fact]
    public async Task Behind_a_pooler_that_drops_the_options_a_source_is_unavailable_with_the_text()
    {
        TestDatabase.ConnectionString();
        using var pooler = new PoolerProxy(TestDatabase.ConnectionString(), strict: false);
        await using var sources = ReaderDatabase.Sources(connection: pooler.ConnectionString);

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(Layers.Layer("reader_tests.roads"), Ct)
        );

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal(Text("Source city"), error.Message);
    }

    /// <summary>PgBouncer with its default settings: 08P01 at the start.</summary>
    [Fact]
    public async Task A_pooler_that_refuses_the_options_gets_the_same_text()
    {
        TestDatabase.ConnectionString();
        using var pooler = new PoolerProxy(TestDatabase.ConnectionString(), strict: true);
        await using var sources = ReaderDatabase.Sources(connection: pooler.ConnectionString);

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(Layers.Layer("reader_tests.roads"), Ct)
        );

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal(Text("Source city, layer layer"), error.Message);
        Assert.Equal(PostgresErrorCodes.ProtocolViolation, (error.InnerException as PostgresException)?.SqlState);
    }

    [Fact]
    public async Task Protocol_violation_is_translated_to_the_pooler_text()
    {
        await using var database = new Database(_city, _ => "Host=db;Username=reader", new PostGisLimits());
        var refused = new PostgresException("secret", "FATAL", "FATAL", PostgresErrorCodes.ProtocolViolation);

        var error = database.Translate(refused, null);

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal(Text("Source city"), error.Message);
        Assert.Equal(Text("Source city, layer roads"), database.Translate(refused, "roads").Message);
    }
}
