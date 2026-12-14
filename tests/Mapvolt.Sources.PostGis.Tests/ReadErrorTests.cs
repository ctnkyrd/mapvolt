using Mapvolt.Core;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Errors that mean something else at a read than at the inspection. Nothing is connected, as in <see cref="SourceErrorTests"/>.</summary>
public sealed class ReadErrorTests
{
    private static async Task<MapvoltException> TranslateAsync(string state, QueryPurpose? purpose)
    {
        var city = new SourceDefinition("city", "env:CITY_DB", GeometryEncoding.Twkb, 1.1);
        await using var database = new Database(city, _ => "Host=db;Username=reader", new PostGisLimits());
        return database.Translate(new PostgresException("secret detail", "ERROR", "ERROR", state), "roads", purpose);
    }

    /// <summary>Trying again does not help, and the database is not down.</summary>
    [Theory]
    [InlineData(QueryPurpose.Map, false)]
    [InlineData(QueryPurpose.Features, true)]
    public async Task A_row_that_PostgreSQL_cannot_send_is_a_limit(QueryPurpose purpose, bool fewerColumns)
    {
        var error = await TranslateAsync(PostgresErrorCodes.ProgramLimitExceeded, purpose);

        Assert.Equal(ErrorKind.LimitReached, error.Kind);
        Assert.Contains("1 GB", error.Message, StringComparison.Ordinal);
        Assert.Equal(fewerColumns, error.Message.Contains("PROPERTYNAME", StringComparison.Ordinal));
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "functions of PostGIS were not found")]
    [InlineData(QueryPurpose.Map, "the table has changed")]
    [InlineData(QueryPurpose.Features, "the table has changed")]
    [InlineData(QueryPurpose.Count, "the table has changed")]
    public async Task A_missing_function_is_PostGIS_only_at_the_inspection(QueryPurpose? purpose, string text)
    {
        var error = await TranslateAsync(PostgresErrorCodes.UndefinedFunction, purpose);

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Contains(text, error.Message, StringComparison.Ordinal);
    }
}
