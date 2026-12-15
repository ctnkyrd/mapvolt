using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>The conditions that only a WFS request has. The expected rows are written by hand, not asked from the database.</summary>
public sealed class RequestFilterTests
{
    private const string Everyone = "1 2 3 4 5 6 7 8 9 10 11";

    private static Compare Is(string column, object value, CompareOperator compare = CompareOperator.Equal) =>
        new(column, compare, value);

    /// <summary>The names hold what a pattern or a statement could take for its own. Row 8 has no values, row 9 an empty name.</summary>
    private static async Task<Asked> StartAsync(RowFilter? filter = null)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            CREATE EXTENSION IF NOT EXISTS citext SCHEMA reader_tests;
            DROP TABLE IF EXISTS reader_tests.asked;
            DROP TYPE IF EXISTS reader_tests.state;
            CREATE TYPE reader_tests.state AS ENUM ('open', 'closed');
            CREATE TABLE reader_tests.asked (
              id int PRIMARY KEY, name text, town text COLLATE "tr-x-icu", short varchar(20), fixed char(5), loose reader_tests.citext,
              state reader_tests.state, code uuid, floors int, cost numeric, built date, ready boolean, tags text[], more jsonb,
              geom geometry(Point, 3857));
            INSERT INTO reader_tests.asked (id, name) VALUES
              (1, 'abc'), (2, 'a%c'), (3, 'a_c'), (4, 'a\c'), (5, 'a''b"c'), (6, 'ABC'), (7, 'xyz'), (8, NULL), (9, ''), (10, 'ab\'), (11, 'ab\\');
            UPDATE reader_tests.asked SET town = 'Isparta', short = 'abc', fixed = 'abc', loose = 'AbC', state = 'open', floors = 1,
              code = 'a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11', cost = 1234567890.123456789012345678, built = '2026-12-15', tags = '{a}' WHERE id = 1;
            UPDATE reader_tests.asked SET town = 'ISPARTA', short = 'abcd', fixed = 'abcde', loose = 'abd', state = 'closed', floors = 2,
              code = 'b0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11', cost = 5, built = '2026-12-14' WHERE id = 2;
            """
        );
        return await Asked.StartAsync(Layers.Layer("reader_tests.asked", filter: filter));
    }

    [Fact]
    public async Task Or_and_Not_follow_SQL_also_where_a_value_is_NULL()
    {
        await using var asked = await StartAsync();

        Assert.Equal("1 2", await asked.IdsAsync(new Or([Is("floors", 1L), Is("floors", 2L)])));
        Assert.Equal("1", await asked.IdsAsync(new Or([Is("floors", 1L)])));
        Assert.Equal("2", await asked.IdsAsync(new Not(Is("floors", 1L)))); // the others have no number of floors
        Assert.Equal("1 2", await asked.IdsAsync(new Not(new IsNull("floors"))));
        Assert.Equal("1 8", await asked.IdsAsync(new Or([Is("floors", 1L), new IsNull("name")])));
        Assert.Equal("2", await asked.IdsAsync(new Not(new Or([Is("floors", 1L), Is("name", "xyz")]))));
        Assert.Equal(
            "1 3 4 5 6 7 9 10 11",
            await asked.IdsAsync(new Not(new AllOf([Is("floors", 2L), Is("name", "a%c")])))
        );
        // AND binds closer than OR, so the second one needs its parentheses.
        Assert.Equal(
            "1 2",
            await asked.IdsAsync(new Or([Is("floors", 2L), new AllOf([Is("floors", 1L), Is("name", "abc")])]))
        );
        Assert.Equal(
            "1",
            await asked.IdsAsync(new AllOf([new Or([Is("floors", 1L), Is("floors", 2L)]), Is("name", "abc")]))
        );
        Assert.Equal("1", await asked.IdsAsync(new Not(new IsNull("tags")))); // an array can be tested for NULL
    }

    [Fact]
    public async Task An_empty_Or_is_false_and_Not_around_it_is_true()
    {
        await using var asked = await StartAsync();

        Assert.Equal("", await asked.IdsAsync(new Or([])));
        Assert.Equal("", await asked.IdsAsync(new Or(default)));
        Assert.Equal(Everyone, await asked.IdsAsync(new Not(new Or([]))));
        Assert.Equal("1", await asked.IdsAsync(new Or([new Or([]), Is("floors", 1L)])));
    }

    /// <summary>% is any text, _ one character, and \ makes data of the next one. Everything else is data already.</summary>
    [Theory]
    [InlineData("a%c", true, "1 2 3 4 5")]
    [InlineData("a%c", false, "1 2 3 4 5 6")]
    [InlineData("a_c", true, "1 2 3 4")]
    [InlineData("a\\%c", true, "2")]
    [InlineData("a\\_c", true, "3")]
    [InlineData("a\\_c", false, "3")]
    [InlineData("a\\\\c", true, "4")]
    [InlineData("a'b\"c", true, "5")]
    [InlineData("abc", true, "1")]
    [InlineData("abc", false, "1 6")]
    [InlineData("ab", true, "")]
    [InlineData("%", true, "1 2 3 4 5 6 7 9 10 11")]
    [InlineData("", true, "9")]
    [InlineData("ab\\\\", true, "10")] // two at the end are one as data
    [InlineData("ab\\\\\\\\", true, "11")]
    [InlineData("' OR true --", true, "")]
    public async Task A_pattern_finds_the_rows_that_it_means(string pattern, bool matchCase, string ids)
    {
        await using var asked = await StartAsync();

        Assert.Equal(ids, await asked.IdsAsync(new Like("name", pattern, matchCase)));
        var others = Everyone.Split(' ').Except(ids.Split(' ')).Except(["8"]); // and NULL is in neither
        Assert.Equal(string.Join(' ', others), await asked.IdsAsync(new Not(new Like("name", pattern, matchCase))));
    }

    /// <summary>Every column that holds text, also where the type adds spaces or ignores the case by itself.</summary>
    [Theory]
    [InlineData("short", "abc", true, "1")]
    [InlineData("fixed", "abc", true, "1")]
    [InlineData("fixed", "abc__", true, "2")]
    [InlineData("loose", "abc", true, "")]
    [InlineData("loose", "AbC", true, "1")]
    [InlineData("loose", "abc", false, "1")]
    [InlineData("state", "op%", true, "1")]
    [InlineData("state", "OPEN", false, "1")]
    [InlineData("state", "unknown", true, "")]
    [InlineData("code", "a0eebc99-%", true, "1")]
    [InlineData("code", "A0EEBC99-%", true, "")]
    [InlineData("code", "A0EEBC99-%", false, "1")]
    [InlineData("town", "Isparta", false, "1 2")] // lower() would make ı of the I in the column, and i of it in the pattern
    [InlineData("town", "ısparta", false, "1 2")]
    [InlineData("town", "isparta", false, "")]
    public async Task Like_works_on_every_kind_of_text(string column, string pattern, bool matchCase, string ids)
    {
        await using var asked = await StartAsync();

        Assert.Equal(ids, await asked.IdsAsync(new Like(column, pattern, matchCase)));
    }

    [Theory]
    [InlineData("floors")]
    [InlineData("cost")]
    [InlineData("built")]
    [InlineData("ready")]
    [InlineData("tags")]
    [InlineData("more")]
    [InlineData("geom")]
    public async Task Like_on_another_type_is_a_mistake_of_the_request(string column)
    {
        await using var asked = await StartAsync();

        var error = await asked.FailsAsync(ErrorKind.InvalidParameter, new Like(column, "1%", true));

        Assert.Contains(column, error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// PostgreSQL finds such a pattern only when a value matches up to its end, so the error would depend on the rows, also
    /// on those outside the layer.
    /// </summary>
    [Theory]
    [InlineData("\\")]
    [InlineData("ab\\")]
    [InlineData("ab\\\\\\")]
    [InlineData("nothing like this\\")]
    public async Task A_pattern_with_a_single_escape_at_its_end_is_refused(string pattern)
    {
        await using var asked = await StartAsync();

        await asked.FailsAsync(ErrorKind.InvalidParameter, new Like("name", pattern, true));
        await asked.FailsAsync(ErrorKind.InvalidParameter, new Not(new Or([new Like("name", pattern, false)])));
    }

    /// <summary>
    /// PostgreSQL cannot turn 1e400 into a double, so a comparison as double fails on that row and tells that it exists. A
    /// number with more digits than a decimal would be rounded, and then 1e-30 finds the rows with 0.
    /// </summary>
    [Fact]
    public async Task A_number_that_cannot_be_sent_exactly_is_refused()
    {
        await using var asked = await StartAsync();

        Assert.Equal("1", await asked.IdsAsync(Is("cost", "1234567890.123456789012345678")));
        Assert.Equal("1 2", await asked.IdsAsync(new AnyOf("cost", ["1234567890.123456789012345678", 5.0, 7L])));
        foreach (var value in new object[] { 1e300, "1e400", "12345678901234567890.1234567890123", "1e-30", 1e-30 })
        {
            await asked.FailsAsync(ErrorKind.InvalidParameter, Is("cost", value, CompareOperator.Less));
            await asked.FailsAsync(ErrorKind.InvalidParameter, new Not(new AnyOf("cost", [5L, value])));
        }
    }

    [Theory]
    [InlineData("state", "open")]
    [InlineData("code", "a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11")]
    [InlineData("ready", true)]
    public async Task An_order_where_there_is_none_is_a_mistake_in_plain_words(string column, object value)
    {
        await using var asked = await StartAsync();

        var error = await asked.FailsAsync(ErrorKind.InvalidParameter, Is(column, value, CompareOperator.Less));

        Assert.Contains(column, error.Message, StringComparison.Ordinal);
        Assert.Contains("can only be equal or not equal", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A filter of a request joins the one of the layer. Whatever is true for all rows is true for those of the layer.</summary>
    [Fact]
    public async Task No_condition_of_a_request_opens_the_filter_of_the_layer()
    {
        foreach (var filter in new RowFilter[] { new AnyOf("id", [1L, 2L]), new Or([Is("id", 1L), Is("id", 2L)]) })
        {
            await using var asked = await StartAsync(filter);

            Assert.Equal("", await asked.IdsAsync(new Or([])));
            foreach (
                var always in new RowFilter[]
                {
                    new Or([new AllOf([])]),
                    new Not(new Or([])),
                    new Or([new IsNull("name"), new Not(new IsNull("name"))]),
                    new Or([Is("id", 1L), new AllOf([])]),
                    new Not(new Like("name", "xyz", true)),
                }
            )
            {
                Assert.Equal("1 2", await asked.IdsAsync(always));
            }
        }
    }
}
