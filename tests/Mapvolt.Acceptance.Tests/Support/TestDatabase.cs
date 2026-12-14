using System.Diagnostics;
using Npgsql;

namespace Mapvolt.Acceptance.Tests.Support;

/// <summary>
/// The database in <c>MAPVOLT_TEST_DB</c>, filled with <c>tests/database/seed.sql</c> once per test run. An advisory
/// lock keeps a second test run on the same database waiting until this one is finished.
/// </summary>
public sealed class TestDatabase : IAsyncLifetime
{
    public const string Variable = "MAPVOLT_TEST_DB";
    private const long RunLock = 7_203_114_001;

    private NpgsqlConnection? _run;
    private Exception? _failure;

    private static string? Configured =>
        Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } value ? value : null;

    /// <summary>Skips the test without a database, and fails it if the seed could not be applied.</summary>
    public string ConnectionString
    {
        get
        {
            Assert.SkipWhen(Configured is null, $"Needs a PostGIS database: set {Variable} to a connection string.");
            return _failure is null
                ? Configured!
                : throw new InvalidOperationException(
                    "tests/database/seed.sql could not be applied: " + _failure.Message,
                    _failure
                );
        }
    }

    public async ValueTask InitializeAsync()
    {
        if (Configured is null)
        {
            return;
        }
        try
        {
            _run = await OpenAsync(Configured);
            await ExecuteAsync(_run, "set lock_timeout = '10min'");
            await ExecuteAsync(_run, $"select pg_advisory_lock({RunLock})");
            await ExecuteAsync(_run, await ReadSeedAsync());
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            _failure = error;
        }
    }

    /// <summary>Holds a table so that every query on it waits, until the result is disposed.</summary>
    public async Task<TableLock> LockAsync(string table)
    {
        var connection = await OpenAsync(ConnectionString);
        await connection.BeginTransactionAsync(); // closing the connection ends it
        await ExecuteAsync(connection, $"lock table {table} in access exclusive mode");
        return new TableLock(connection, await OpenAsync(ConnectionString));
    }

    public async Task<T> ReadAsync<T>(string sql)
    {
        await using var connection = await OpenAsync(ConnectionString);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync()
    {
        if (_run is not null)
        {
            await _run.DisposeAsync();
        }
    }

    private static async Task<NpgsqlConnection> OpenAsync(string text)
    {
        // No pool: closing ends the session and with it every lock.
        var settings = new NpgsqlConnectionStringBuilder(text)
        {
            Pooling = false,
            CommandTimeout = 0,
            ApplicationName = "mapvolt-acceptance-tests",
        };
        var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> ReadSeedAsync()
    {
        await using var stream = typeof(TestDatabase).Assembly.GetManifestResourceStream("seed.sql")!;
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }
}

/// <summary>A locked table, and a view on the sessions that wait for it.</summary>
public sealed class TableLock(NpgsqlConnection holder, NpgsqlConnection observer) : IAsyncDisposable
{
    /// <summary>Number of sessions that wait for this lock at this moment. A waiting query counts as running.</summary>
    public async Task<long> CountWaitingAsync()
    {
        await using var command = new NpgsqlCommand(
            $"select count(*) from pg_stat_activity where {holder.ProcessID} = any (pg_blocking_pids(pid))",
            observer
        );
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Returns as soon as the number of waiting sessions fits, and says how long that took.</summary>
    public async Task<TimeSpan> UntilWaitingAsync(Predicate<long> fits, TimeSpan limit, string expectation)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var waiting = await CountWaitingAsync();
            if (fits(waiting))
            {
                return watch.Elapsed;
            }
            Assert.True(watch.Elapsed < limit, $"{expectation}: after {limit} there are {waiting} waiting queries.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await holder.DisposeAsync();
        await observer.DisposeAsync();
    }
}
