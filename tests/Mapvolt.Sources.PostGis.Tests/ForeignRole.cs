using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A user whose own settings write dates, times, intervals and numbers in another way. The settings of a role count
/// only when it logs in, so this role really exists while the test runs, and only in the cluster of the test database.
/// The lock of <see cref="ReaderDatabase"/> keeps a second run from dropping it.
/// </summary>
internal sealed class ForeignRole : IAsyncDisposable
{
    public const string Name = "mapvolt_reader_tests_foreign";

    private const string Drop = $"""
        DO $$ BEGIN IF EXISTS (SELECT FROM pg_roles WHERE rolname = '{Name}') THEN DROP OWNED BY {Name}; END IF; END $$;
        DROP ROLE IF EXISTS {Name};
        """;

    public required string Connection { get; init; }

    /// <param name="timeZone">The time zone of its sessions.</param>
    /// <param name="more">More SQL about the role. What it gives ends with the role.</param>
    public static async Task<ForeignRole> CreateAsync(string timeZone, string more = "")
    {
        var own = TestDatabase.ConnectionString();
        var password = Guid.NewGuid().ToString("N");
        await ReaderDatabase.RunAsync(
            $"""
            {Drop}
            CREATE ROLE {Name} LOGIN PASSWORD '{password}';
            ALTER ROLE {Name} SET DateStyle = 'SQL, DMY';
            ALTER ROLE {Name} SET IntervalStyle = 'postgres_verbose';
            ALTER ROLE {Name} SET extra_float_digits = 0;
            ALTER ROLE {Name} SET TimeZone = '{timeZone}';
            ALTER ROLE {Name} SET search_path = public, pg_catalog;
            GRANT USAGE ON SCHEMA reader_tests TO {Name};
            GRANT SELECT ON ALL TABLES IN SCHEMA reader_tests TO {Name};
            {more}
            """
        );
        var connection = new NpgsqlConnectionStringBuilder(own) { Username = Name, Password = password };

        // Without this a role whose settings do not count would prove nothing.
        await using var control = new NpgsqlConnection(connection.ConnectionString + ";Pooling=false");
        await control.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("SELECT '2026-12-14'::date::text", control);
        Assert.Equal("14/12/2026", await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        return new ForeignRole { Connection = connection.ConnectionString };
    }

    public async ValueTask DisposeAsync() => await ReaderDatabase.RunAsync(Drop);
}
