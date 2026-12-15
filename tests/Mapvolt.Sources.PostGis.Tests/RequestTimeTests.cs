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
    [InlineData("2020-01-01T00:00:00.0000000")]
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
    [InlineData("day", "2020-01-01T00:00:00.00000000", "Write it as 2026-12-31")]
    [InlineData("day", "10:30", "Write it as 2026-12-31")]
    [InlineData("day", "01/02/2026", "Write it as 2026-12-31")]
    [InlineData("day", "1 Jan 2020", "Write it as 2026-12-31")]
    [InlineData("day", "20200101", "Write it as 2026-12-31")]
    [InlineData("at", "2020-01-01T10:30:00Z", "Write it as 2026-12-31T10:30:00, without a zone")]
    [InlineData("at", "2020-01-01T10:30:00+03:00", "Write it as 2026-12-31T10:30:00, without a zone")]
    [InlineData("at", "01/02/2026", "does not fit column at")]
    [InlineData("at", "1 Jan 2020 10:30", "does not fit column at")]
    [InlineData("at", "2020-01-01T10:30:00.12345650", "does not fit column at")]
    [InlineData("at", "10:30", "does not fit column at")]
    [InlineData("at", "10:30:00.1234567", "does not fit column at")]
    [InlineData("at", "2020-01-01 10 AM", "does not fit column at")]
    [InlineData("atz", "01/02/2026 10:30", "does not fit column atz")]
    [InlineData("atz", "1 Jan 2020", "does not fit column atz")]
    [InlineData("atz", "2020-01-01T10:30:00.12345678Z", "does not fit column atz")]
    [InlineData("atz", "10:30Z", "does not fit column atz")]
    [InlineData("clock", "10:30Z", "does not fit column clock")]
    [InlineData("clock", "10:30+03:00", "does not fit column clock")]
    [InlineData("clock", "10:30 AM", "does not fit column clock")]
    [InlineData("clock", "10:30:00.12345670", "does not fit column clock")]
    [InlineData("clock", "10 AM", "does not fit column clock")]
    [InlineData("clock", "2020-01-01T10:30:00", "does not fit column clock")]
    public async Task A_time_that_is_not_ISO_or_does_not_fit_the_column_is_refused_also_in_a_layer(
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

        // One reader for requests and the filters of layers.
        await using var sources = ReaderDatabase.Sources();
        var layer = Layers.Layer("reader_tests.times", filter: Is(column, value));
        var refused = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(layer, TestContext.Current.CancellationToken)
        );
        Assert.Equal(ErrorKind.InvalidParameter, refused.Kind);
        Assert.Contains(text, refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// .NET holds seven decimals, PostgreSQL six. The seventh is rounded half to even, as PostgreSQL does, also where
    /// the second changes. The expected rows come from PostgreSQL itself, for a request and for the filter of a layer.
    /// </summary>
    [Theory]
    [InlineData("10:30:00.1234565")] // a tie, rounded down to the even 6
    [InlineData("10:30:00.1234575")] // a tie, rounded up to the even 8
    [InlineData("10:30:00.1234564")]
    [InlineData("10:30:00.1234566")]
    [InlineData("10:30:00.0000005")]
    [InlineData("10:30:00.0000015")]
    [InlineData("23:59:59.9999995")] // the next day
    [InlineData("23:59:59.9999985")]
    [InlineData("10:30:00.1234560")]
    public async Task A_seventh_decimal_is_rounded_as_PostgreSQL_rounds_it(string time)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            SET TimeZone = 'UTC';
            DROP TABLE IF EXISTS reader_tests.fine_times;
            CREATE TABLE reader_tests.fine_times (id int GENERATED ALWAYS AS IDENTITY PRIMARY KEY, at timestamp, atz timestamptz,
                                                  clock time, geom geometry(Point, 3857));
            INSERT INTO reader_tests.fine_times (at, atz, clock)
              SELECT t, t AT TIME ZONE 'UTC', t::time
              FROM generate_series(-3, 3) i, LATERAL (SELECT '2020-01-01 {time}'::timestamp + i * interval '1 microsecond' AS t) s;
            """
        );
        (string Column, string Value, string Sql)[] cases =
        [
            ("at", $"2020-01-01T{time}", $"at = '2020-01-01 {time}'::timestamp"),
            ("at", $"2020-01-01 {time}", $"at = '2020-01-01 {time}'::timestamp"),
            ("atz", $"2020-01-01T{time}Z", $"atz = '2020-01-01 {time}+00'::timestamptz"),
            ("atz", $"2020-01-01T{time}", $"atz = '2020-01-01 {time}+00'::timestamptz"),
        ];
        if (!time.StartsWith("23:59:59.99999", StringComparison.Ordinal))
        {
            cases = [.. cases, ("clock", time, $"clock = '{time}'::time")]; // PostgreSQL makes 24:00:00 of the other
        }
        foreach (var (column, value, sql) in cases)
        {
            var expected = await ReaderDatabase.ListAsync<int>(
                $"SELECT id FROM reader_tests.fine_times WHERE {sql} ORDER BY id"
            );
            await using var asked = await Asked.StartAsync(Layers.Layer("reader_tests.fine_times"));
            await using var layer = await Asked.StartAsync(
                Layers.Layer("reader_tests.fine_times", filter: Is(column, value))
            );

            Assert.Single(expected);
            Assert.Equal(string.Join(' ', expected), await asked.IdsAsync(Is(column, value)));
            Assert.Equal(string.Join(' ', expected), await layer.IdsAsync());
        }
    }
}
