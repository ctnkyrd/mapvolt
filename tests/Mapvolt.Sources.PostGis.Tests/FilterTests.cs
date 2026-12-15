using System.Globalization;
using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Every condition is compared with SQL that was written by hand.</summary>
public sealed class FilterTests
{
    private static readonly LayerDefinition _layer = Layers.Layer("reader_tests.filters");

    private static async Task CreateAsync()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.filters;
            DROP TYPE IF EXISTS reader_tests.mood;
            DROP DOMAIN IF EXISTS reader_tests.amount;
            CREATE TYPE reader_tests.mood AS ENUM ('sad', 'ok');
            CREATE DOMAIN reader_tests.amount AS int CHECK (value > -1000);
            CREATE TABLE reader_tests.filters (
              id int PRIMARY KEY, t text, c char(5), i int, s smallint, big bigint, r real, d double precision, n numeric(12, 3),
              b boolean, day date, at timestamp, atz timestamptz, clock time, u uuid, m reader_tests.mood, a reader_tests.amount,
              j jsonb, geom geometry(Point, 3857));
            INSERT INTO reader_tests.filters VALUES
              (1, 'İstanbul', 'ab', 1, 1, 9007199254740993, 0.1, 0.1, 0.1, true, '2026-01-01', '2026-01-01 12:00', '2026-01-01 12:00+00', '08:00', '00000000-0000-0000-0000-000000000001', 'ok', 5, '{}', 'SRID=3857;POINT(1 1)'),
              (2, 'ıstanbul', 'b', 2, 2, 9007199254740992, 0.2, 0.2, 0.2, false, '2026-02-01', '2026-02-01 12:00', '2026-02-01 12:00+03', '09:00', '00000000-0000-0000-0000-000000000002', 'sad', 6, '{}', 'SRID=3857;POINT(2 2)'),
              (3, 'Istanbul', 'c', -3, -3, -5, -1.5, -1.5, 1000.125, true, '2026-03-01', '2026-03-01 12:00', '2026-03-01 12:00+00', '10:00', '00000000-0000-0000-0000-000000000003', 'ok', 7, '{}', 'SRID=3857;POINT(3 3)'),
              (4, '', NULL, 10, 10, 10, 'NaN', 10, 10, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 'SRID=3857;POINT(4 4)'),
              (5, NULL, 'ab', NULL, NULL, NULL, NULL, NULL, NULL, false, '2026-01-01', NULL, NULL, NULL, NULL, 'ok', NULL, NULL, 'SRID=3857;POINT(5 5)'),
              (6, '5', '5', 5, 5, 5, 5, 5, 5, true, '2025-12-31', '2025-12-31 23:59:59.999', '2025-12-31 23:59:59.999+00', '23:59', '00000000-0000-0000-0000-000000000006', 'sad', -5, '{}', 'SRID=3857;POINT(6 6)');
            """
        );
    }

    private static async Task SameAsync(RowFilter filter, string sql)
    {
        var expected = await ReaderDatabase.ListAsync<int>(
            $"SELECT id FROM reader_tests.filters WHERE {sql} ORDER BY id"
        );
        var asFilter = await Layers.ReadAsync(_layer with { Filter = filter }, box: Layers.Everything);
        var asRule = await Layers.ReadAsync(
            _layer,
            box: Layers.Everything,
            conditions: [filter],
            style: Layers.Style(Layers.Rule(0))
        );

        Assert.Equal(expected.Select(id => (long)id), asFilter.Ids());
        Assert.Equal(expected.Select(id => (long)id), asRule.Ids());
    }

    private static Compare Is(string column, object value, CompareOperator compare = CompareOperator.Equal) =>
        new(column, compare, value);

    [Fact]
    public async Task Text_with_Turkish_letters_matches_exactly()
    {
        await CreateAsync();

        await SameAsync(Is("t", "İstanbul"), "t = 'İstanbul'");
        await SameAsync(Is("t", "ıstanbul"), "t = 'ıstanbul'");
        await SameAsync(Is("t", "istanbul"), "t = 'istanbul'");
        await SameAsync(Is("t", ""), "t = ''");
        await SameAsync(Is("t", "İstanbul", CompareOperator.NotEqual), "t <> 'İstanbul'");
        await SameAsync(Is("t", "I", CompareOperator.GreaterOrEqual), "t >= 'I'");
        await SameAsync(
            new AnyOf("t", ["ıstanbul", "5", "'; DROP TABLE reader_tests.filters; --"]),
            "t IN ('ıstanbul', '5')"
        );
        await SameAsync(Is("c", "ab"), "c = 'ab'");
    }

    [Fact]
    public async Task Numbers_take_the_type_of_the_column()
    {
        await CreateAsync();

        foreach (var column in new[] { "i", "s", "big", "a" })
        {
            await SameAsync(Is(column, 5L), $"{column} = 5");
            await SameAsync(Is(column, 5.0), $"{column} = 5");
            await SameAsync(Is(column, "5"), $"{column} = 5");
            await SameAsync(Is(column, 1.5, CompareOperator.Greater), $"{column} > 1.5");
            await SameAsync(Is(column, -3L, CompareOperator.LessOrEqual), $"{column} <= -3");
            await SameAsync(new AnyOf(column, [5L, 10L, 99L]), $"{column} IN (5, 10, 99)");
        }

        // 2^53 + 1 is not a double: it must travel as an integer.
        await SameAsync(Is("big", 9007199254740993L), "big = 9007199254740993");
        // 0.1 as real is another number than 0.1 as double.
        await SameAsync(Is("r", 0.1), "id = 1");
        await SameAsync(Is("r", 0.2, CompareOperator.LessOrEqual), "r <= 0.2::real");
        await SameAsync(Is("d", 0.1), "id = 1");
        await SameAsync(Is("n", 0.1), "n = 0.1");
        await SameAsync(new AnyOf("n", [1000.125, 10L]), "n IN (1000.125, 10)");
        await SameAsync(Is("n", 7.9e28, CompareOperator.Less), "n < 79000000000000000000000000000");
    }

    [Fact]
    public async Task Other_types_and_NULL()
    {
        await CreateAsync();

        await SameAsync(Is("b", true), "b");
        await SameAsync(Is("b", true, CompareOperator.NotEqual), "b <> true");
        await SameAsync(Is("day", "2026-01-01"), "day = '2026-01-01'");
        await SameAsync(Is("day", "2026-01-01", CompareOperator.Less), "day < '2026-01-01'");
        await SameAsync(Is("at", "2026-01-01T12:00:00"), "at = '2026-01-01 12:00'");
        await SameAsync(Is("atz", "2026-02-01T12:00:00+03:00"), "id = 2");
        await SameAsync(Is("atz", "2026-01-01T12:00:00"), "id = 1"); // without a zone: UTC
        await SameAsync(Is("clock", "09:00", CompareOperator.GreaterOrEqual), "clock >= '09:00'");
        await SameAsync(Is("u", "00000000-0000-0000-0000-000000000002"), "id = 2");
        await SameAsync(Is("m", "ok"), "m = 'ok'");
        await SameAsync(new AnyOf("m", ["ok", "unknown"]), "m = 'ok'");
        await SameAsync(new IsNull("t"), "t IS NULL");
        await SameAsync(new IsNull("j"), "j IS NULL");
        await SameAsync(new AnyOf("t", []), "false");
        await SameAsync(new AllOf([]), "true");
        await SameAsync(
            new AllOf([Is("i", 1L, CompareOperator.GreaterOrEqual), Is("i", 5L, CompareOperator.Less), Is("b", true)]),
            "i >= 1 AND i < 5 AND b"
        );
    }

    [Theory]
    [InlineData("i", "abc", "does not fit column i")]
    [InlineData("i", true, "does not fit column i")]
    [InlineData("t", 5L, "Write the value in quotes")]
    [InlineData("t", true, "Write the value in quotes")]
    [InlineData("day", "31.12.2026", "2026-12-31")]
    [InlineData("b", "yes", "does not fit column b")]
    [InlineData("j", "{}", "cannot be compared")]
    [InlineData("geom", "x", "cannot be compared")]
    [InlineData("T", "x", "no column T")]
    [InlineData("t\" = '' OR true --", "x", "no column")]
    public async Task A_value_that_does_not_fit_is_an_error_and_not_an_empty_map(
        string column,
        object value,
        string text
    )
    {
        await CreateAsync();

        var error = await Assert.ThrowsAsync<MapvoltException>(() =>
            Layers.ReadAsync(_layer with { Filter = Is(column, value) })
        );

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Contains(text, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_first_active_rule_wins_and_rows_without_a_rule_are_not_read()
    {
        await CreateAsync();
        RowFilter[] conditions = [Is("i", 5L), Is("b", true), new IsNull("t")];
        var style = Layers.Style(
            Layers.Rule(0, from: 5000), // not active at 1:1000
            Layers.Rule(1, from: 1000, to: 1001),
            Layers.Rule(0),
            Layers.Rule(2),
            Layers.Rule(1, to: 1000) // the upper end does not belong to the range
        );

        var answer = await Layers.ReadAsync(_layer, box: Layers.Everything, conditions: conditions, style: style);

        Assert.Equal([(1L, 1), (3L, 1), (5L, 3), (6L, 1)], answer.Shapes.Select(s => (s.Id(), s.Rule)).Order());
        Assert.Equal(4, answer.Rows);

        var withRest = Layers.Style(Layers.Rule(0), Layers.Rule(-1), Layers.Rule(1));
        answer = await Layers.ReadAsync(_layer, box: Layers.Everything, conditions: conditions, style: withRest);
        Assert.Equal([(6L, 0)], answer.Shapes.Where(s => s.Rule == 0).Select(s => (s.Id(), s.Rule)));
        Assert.Equal(5, answer.Shapes.Count(s => s.Rule == 1));
    }
}
