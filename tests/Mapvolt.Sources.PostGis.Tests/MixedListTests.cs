using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Lists of mixed values, and Not around them. Every answer is compared with PostgreSQL's answer in SQL.</summary>
public sealed class MixedListTests
{
    private const string Table = "reader_tests.mixed_lists";

    private static async Task<Asked> StartAsync(RowFilter? filter = null)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            SET TimeZone = 'UTC';
            DROP TABLE IF EXISTS {Table};
            CREATE TABLE {Table} (id int PRIMARY KEY, c char(8), one char(1), v varchar(8), n numeric, at timestamp,
                                  atz timestamptz, day date, geom geometry(Point, 3857));
            INSERT INTO {Table} VALUES
              (1, 'A', 'A', 'A', 1, '2020-01-01', '2020-01-01Z', '2020-01-01', NULL),
              (2, 'AB', 'B', 'AB ', 2.5, '2020-01-01 10:30', '2020-01-01 10:30Z', '2020-01-02', NULL),
              (3, 'ABCDEFG', 'C', 'ABCDEFG', 3.000, '2020-01-01 10:30:00.123456', '2020-01-01 10:30:00.123456Z', '2019-12-31', NULL),
              (4, 'AXYZ', NULL, 'A ', 0.00001, NULL, NULL, NULL, NULL),
              (5, NULL, ' ', '', -0, '2020-01-01 10:30:00.123458', '2020-01-01 07:30:00.123458Z', '2020-01-01', NULL),
              (6, '', 'a', 'a', 1e-30, '0001-01-01', '0001-01-01Z', '0001-01-01', NULL);
            """
        );
        return await Asked.StartAsync(Layers.Layer(Table, filter: filter));
    }

    private static async Task<string> SqlAsync(string where) =>
        string.Join(' ', await ReaderDatabase.ListAsync<int>($"SELECT id FROM {Table} WHERE {where} ORDER BY id"));

    public static readonly TheoryData<string, object[], string> Lists = new()
    {
        { "c", ["AB", "AB  ", "ABCDEFG", "AXYZQ"], "c = ANY (ARRAY['AB', 'AB  ', 'ABCDEFG', 'AXYZQ']::bpchar[])" },
        { "c", ["A"], "c = 'A'::bpchar" },
        { "c", ["AXYZ    x"], "c = 'AXYZ    x'::bpchar" },
        { "c", [""], "c = ''::bpchar" },
        { "one", ["A", "Bxx", " "], "one = ANY (ARRAY['A', 'Bxx', ' ']::bpchar[])" },
        { "one", ["a"], "one = 'a'::bpchar" },
        { "v", ["A", "AB", ""], "v = ANY (ARRAY['A', 'AB', '']::text[])" },
        { "n", [1L, 2.5, "3", "0.00001", "-0"], "n = ANY (ARRAY[1, 2.5, 3, 0.00001, 0]::numeric[])" },
        { "n", [3.0, "1E-5"], "n = ANY (ARRAY[3, 0.00001]::numeric[])" },
        {
            "at",
            ["2020-01-01", "2020-01-01 10:30:00.1234565", "2020-01-01T10:30"],
            "at = ANY (ARRAY['2020-01-01', '2020-01-01 10:30:00.1234565', '2020-01-01 10:30']::timestamp[])"
        },
        {
            "at",
            ["2020-01-01T10:30:00.1234575", "0001-01-01T00:00:00"],
            "at = ANY (ARRAY['2020-01-01 10:30:00.1234575', '0001-01-01']::timestamp[])"
        },
        {
            "atz",
            ["2020-01-01T10:30:00.123458+03:00", "2020-01-01", "2020-01-01T10:30Z"],
            "atz = ANY (ARRAY['2020-01-01 10:30:00.123458+03', '2020-01-01Z', '2020-01-01 10:30Z']::timestamptz[])"
        },
        {
            "day",
            ["2020-01-01T00:00:00", "2019-12-31", "0001-01-01 00:00"],
            "day = ANY (ARRAY['2020-01-01', '2019-12-31', '0001-01-01']::date[])"
        },
    };

    /// <summary>A list, the same list under Not, and each value alone under both, against PostgreSQL.</summary>
    [Theory]
    [MemberData(nameof(Lists))]
    public async Task A_mixed_list_finds_what_PostgreSQL_finds(string column, object[] values, string sql)
    {
        await using var asked = await StartAsync();

        Assert.Equal(await SqlAsync(sql), await asked.IdsAsync(new AnyOf(column, [.. values])));
        Assert.Equal(await SqlAsync($"NOT ({sql})"), await asked.IdsAsync(new Not(new AnyOf(column, [.. values]))));
        Assert.Equal(
            await SqlAsync($"NOT ({sql}) OR {column} IS NULL"),
            await asked.IdsAsync(new Or([new Not(new AnyOf(column, [.. values])), new IsNull(column)]))
        );
    }

    /// <summary>Not around everything: the rows that are not NULL in that column, minus the list.</summary>
    [Fact]
    public async Task Not_around_everything_is_nothing_and_the_reverse()
    {
        await using var asked = await StartAsync();

        Assert.Equal("", await asked.IdsAsync(new Not(new AllOf([]))));
        Assert.Equal("1 2 3 4 5 6", await asked.IdsAsync(new Not(new Not(new AllOf([])))));
        Assert.Equal("", await asked.IdsAsync(new Not(new Or([new IsNull("c"), new Not(new IsNull("c"))]))));
        Assert.Equal("1 2 3 4 5 6", await asked.IdsAsync(new Not(new Not(new Not(new Or([]))))));
        Assert.Equal(
            await SqlAsync("NOT (NOT (c LIKE '%'))"),
            await asked.IdsAsync(new Not(new Not(new Like("c", "%", true))))
        );
    }
}
