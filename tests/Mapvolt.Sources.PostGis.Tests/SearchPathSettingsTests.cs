using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Every connection of the reader searches only pg_catalog and pg_temp, whatever the operator's text, the role or an
/// earlier lease set. The statements name every other schema.
/// </summary>
public sealed class SearchPathSettingsTests
{
    private const string Pin = "pg_catalog,pg_temp";

    private static readonly SourceDefinition _city = new("city", "env:CITY_DB", GeometryEncoding.Twkb, 1.1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Read back from the finished text, as the driver does it.
    private static NpgsqlConnectionStringBuilder Settings(string text) =>
        new(Database.Settings(text, _city, new PostGisLimits()).ConnectionString);

    private static async Task<(string Path, int Backend)> PathAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_catalog.current_setting('search_path'), pg_catalog.pg_backend_pid()",
            connection
        );
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return (reader.GetString(0), reader.GetInt32(1));
    }

    [Theory]
    [InlineData("Host=db;Search Path=public;Username=reader")]
    [InlineData("Host=db;SearchPath=public;Username=reader")]
    [InlineData("Host=db;search path=evil,pg_catalog;Username=reader")]
    public void A_search_path_in_the_text_is_removed(string text)
    {
        var settings = Settings(text);

        Assert.Null(settings.SearchPath);
        // Options holds our own -c search_path, so only the key of the driver must be gone.
        Assert.DoesNotContain("Search Path=", settings.ConnectionString, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Host=db;No Reset On Close=true;Username=reader")]
    [InlineData("Host=db;NoResetOnClose=true;Username=reader")]
    public void The_session_is_always_reset_between_leases(string text) => Assert.False(Settings(text).NoResetOnClose);

    /// <summary>Of two settings of one name in the options, PostgreSQL takes the last.</summary>
    [Theory]
    [InlineData("Host=db;Username=reader")]
    [InlineData("Host=db;Options=-c search_path=public;Username=reader")]
    [InlineData("Host=db;Options='-c search_path=evil,pg_catalog -c work_mem=64MB';Username=reader")]
    public void The_options_end_with_the_pinned_search_path(string text) =>
        Assert.EndsWith(" -c search_path=pg_catalog,pg_temp", Settings(text).Options, StringComparison.Ordinal);

    [Theory]
    [InlineData("")]
    [InlineData(";Search Path=public")]
    [InlineData(";Search Path=public;No Reset On Close=true")]
    [InlineData(";Options=-c search_path=public")]
    public async Task A_lease_searches_only_pg_catalog_and_pg_temp(string extra)
    {
        var text = TestDatabase.ConnectionString() + extra;
        await using var database = new Database(_city, _ => text, new PostGisLimits());
        await using var lease = await database.OpenAsync(Ct);

        Assert.Equal(Pin, (await PathAsync(lease.Connection)).Path);
    }

    [Fact]
    public async Task A_search_path_of_the_role_does_not_count()
    {
        TestDatabase.ConnectionString();
        await using var role = await ForeignRole.CreateAsync("Asia/Tokyo");
        await using (var control = new NpgsqlConnection(role.Connection + ";Pooling=false"))
        {
            await control.OpenAsync(Ct);
            Assert.Equal("public, pg_catalog", (await PathAsync(control)).Path); // the role's setting counts
        }

        await using var database = new Database(_city, _ => role.Connection, new PostGisLimits());
        await using var lease = await database.OpenAsync(Ct);

        Assert.Equal(Pin, (await PathAsync(lease.Connection)).Path);
    }

    /// <summary>One connection, so the second lease gets the same backend, also when the text asks to keep the session.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(";No Reset On Close=true")]
    public async Task A_search_path_set_in_an_earlier_lease_does_not_outlive_it(string extra)
    {
        var text = TestDatabase.ConnectionString() + extra;
        await using var database = new Database(_city, _ => text, new PostGisLimits { MaxConnections = 1 });
        int backend;
        await using (var lease = await database.OpenAsync(Ct))
        {
            await using var set = new NpgsqlCommand("SET search_path = public, pg_catalog", lease.Connection);
            await set.ExecuteNonQueryAsync(Ct);
            (var path, backend) = await PathAsync(lease.Connection);
            Assert.Equal("public, pg_catalog", path);
        }

        await using (var lease = await database.OpenAsync(Ct))
        {
            Assert.Equal((Pin, backend), await PathAsync(lease.Connection));
        }
    }
}
