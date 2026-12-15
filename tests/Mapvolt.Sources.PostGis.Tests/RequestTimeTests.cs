using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Times in ISO 8601 only, as clients write them. Nothing is guessed: 01/02/2026 could be the first of February or the
/// second of January. The dates here are ordinary ones; the first and last day of a type are tested elsewhere.
/// </summary>
public sealed class RequestTimeTests
{
    private static async Task<Asked> StartAsync()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.times;
            CREATE TABLE reader_tests.times (id int PRIMARY KEY, day date, at timestamp, atz timestamptz, clock time,
                                             geom geometry(Point, 3857));
            INSERT INTO reader_tests.times VALUES
              (1, '2020-01-01', '2020-01-01 10:30', '2020-01-01 10:30+00', '10:30', NULL),
              (2, '2020-01-02', '2020-01-01 00:00', '2020-01-01 13:30+03', '10:30:00.123456', NULL),
              (3, '2019-12-31', '2020-01-01 10:30:00.123456', '2020-01-01 10:30:00.123456+00', '23:00', NULL);
            """
        );
        return await Asked.StartAsync(Layers.Layer("reader_tests.times"));
    }

    private static Compare Is(string column, string value, CompareOperator compare = CompareOperator.Equal) =>
        new(column, compare, value);

    /// <summary>GDAL writes every date with the time 00:00:00.</summary>
    [Theory]
    [InlineData("2020-01-01")]
    [InlineData("2020-01-01T00:00:00")]
    [InlineData("2020-01-01 00:00")]
    [InlineData("2020-01-01T00:00")]
    [InlineData("2020-01-01 00:00:00.000000")]
    public async Task A_date_with_midnight_is_the_date_under_every_operator(string value)
    {
        await using var asked = await StartAsync();

        Assert.Equal("1", await asked.IdsAsync(Is("day", value)));
        Assert.Equal("2 3", await asked.IdsAsync(Is("day", value, CompareOperator.NotEqual)));
        Assert.Equal("2", await asked.IdsAsync(Is("day", value, CompareOperator.Greater)));
        Assert.Equal("1 2", await asked.IdsAsync(Is("day", value, CompareOperator.GreaterOrEqual)));
        Assert.Equal("3", await asked.IdsAsync(Is("day", value, CompareOperator.Less)));
        Assert.Equal("1 3", await asked.IdsAsync(Is("day", value, CompareOperator.LessOrEqual)));
        Assert.Equal("1 3", await asked.IdsAsync(new AnyOf("day", [value, "2019-12-31"])));
    }

    [Theory]
    [InlineData("2020-01-01T10:30:00", "1")]
    [InlineData("2020-01-01 10:30", "1")]
    [InlineData("2020-01-01", "2")] // midnight
    [InlineData("2020-01-01T10:30:00.123456", "3")]
    public async Task A_time_without_a_zone_is_taken_as_written(string value, string ids)
    {
        await using var asked = await StartAsync();

        Assert.Equal(ids, await asked.IdsAsync(Is("at", value)));
    }

    [Theory]
    [InlineData("2020-01-01T10:30:00", "1 2")] // UTC
    [InlineData("2020-01-01 10:30", "1 2")]
    [InlineData("2020-01-01T10:30:00Z", "1 2")]
    [InlineData("2020-01-01T13:30:00+03:00", "1 2")]
    [InlineData("2020-01-01T07:30:00-03:00", "1 2")]
    [InlineData("2020-01-01T10:30:00.123456Z", "3")]
    [InlineData("2020-01-01", "")]
    public async Task A_time_with_a_zone_is_converted_and_one_without_is_UTC(string value, string ids)
    {
        await using var asked = await StartAsync();

        Assert.Equal(ids, await asked.IdsAsync(Is("atz", value)));
    }

    [Theory]
    [InlineData("10:30", "1")]
    [InlineData("10:30:00", "1")]
    [InlineData("10:30:00.123456", "2")]
    public async Task A_time_of_day_is_found(string value, string ids)
    {
        await using var asked = await StartAsync();

        Assert.Equal(ids, await asked.IdsAsync(Is("clock", value)));
    }

    /// <summary>
    /// PostgreSQL would compare a date with its midnight, so = would be empty without a word and &lt; would hold that day.
    /// A column without a zone would drop a zone without a word.
    /// </summary>
    [Theory]
    [InlineData("day", "2020-01-01T10:30:00", "Write it as 2026-12-31")]
    [InlineData("day", "2020-01-01T00:00:00Z", "Write it as 2026-12-31")]
    [InlineData("day", "2020-01-01T00:00:00+03:00", "Write it as 2026-12-31")]
    [InlineData("day", "2020-01-01 00:00:01", "Write it as 2026-12-31")]
    [InlineData("day", "2020-01-01T00:00:00.0000000", "Write it as 2026-12-31")]
    [InlineData("day", "01/02/2026", "Write it as 2026-12-31")]
    [InlineData("day", "1 Jan 2020", "Write it as 2026-12-31")]
    [InlineData("day", "20200101", "Write it as 2026-12-31")]
    [InlineData("at", "2020-01-01T10:30:00Z", "Write it as 2026-12-31T10:30:00, without a zone")]
    [InlineData("at", "2020-01-01T10:30:00+03:00", "Write it as 2026-12-31T10:30:00, without a zone")]
    [InlineData("at", "01/02/2026", "does not fit column at")]
    [InlineData("at", "1 Jan 2020 10:30", "does not fit column at")]
    [InlineData("at", "2020-01-01T10:30:00.1234567", "does not fit column at")]
    [InlineData("atz", "01/02/2026 10:30", "does not fit column atz")]
    [InlineData("atz", "1 Jan 2020", "does not fit column atz")]
    [InlineData("atz", "2020-01-01T10:30:00.1234567Z", "does not fit column atz")]
    [InlineData("clock", "10:30Z", "does not fit column clock")]
    [InlineData("clock", "10:30+03:00", "does not fit column clock")]
    [InlineData("clock", "10:30 AM", "does not fit column clock")]
    [InlineData("clock", "10:30:00.1234567", "does not fit column clock")]
    [InlineData("clock", "2020-01-01T10:30:00", "does not fit column clock")]
    public async Task A_time_that_is_not_ISO_or_does_not_fit_the_column_is_refused(
        string column,
        string value,
        string text
    )
    {
        await using var asked = await StartAsync();

        foreach (var compare in new[] { CompareOperator.Equal, CompareOperator.NotEqual, CompareOperator.Less })
        {
            var error = await asked.FailsAsync(ErrorKind.InvalidParameter, Is(column, value, compare));
            Assert.Contains(text, error.Message, StringComparison.Ordinal);
        }

        var fits = column switch
        {
            "day" => "2020-01-01",
            "clock" => "10:30",
            _ => "2020-01-01T10:30:00",
        };
        Assert.NotEmpty(await asked.IdsAsync(new AnyOf(column, [fits])));
        await asked.FailsAsync(ErrorKind.InvalidParameter, new Not(new AnyOf(column, [fits, value])));
    }
}
