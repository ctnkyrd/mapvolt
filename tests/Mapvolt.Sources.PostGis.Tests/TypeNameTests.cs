using System.Text.RegularExpressions;
using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A client learns the names of the columns and their published types, never a type of the database: the name of an
/// enum or a domain is the operator's, and <c>_int4</c> is PostgreSQL's own. The operator may see them, at the
/// inspection, because they help him.
/// </summary>
public sealed class TypeNameTests
{
    private const string Table = "reader_tests.type_names";

    private static readonly object[] _values = [true, "x", "", 1L, 1.5, 1e300, "1e-30", "2026-13-45", "10 AM"];

    private static async Task CreateAsync()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Table};
            DROP TYPE IF EXISTS reader_tests.tn_level;
            DROP TYPE IF EXISTS reader_tests.tn_pair;
            DROP DOMAIN IF EXISTS reader_tests.tn_amount;
            DROP DOMAIN IF EXISTS reader_tests.tn_code;
            CREATE EXTENSION IF NOT EXISTS citext SCHEMA reader_tests;
            CREATE TYPE reader_tests.tn_level AS ENUM ('low', 'high');
            CREATE TYPE reader_tests.tn_pair AS (a int, b text);
            CREATE DOMAIN reader_tests.tn_amount AS int CHECK (VALUE > -1000);
            CREATE DOMAIN reader_tests.tn_code AS varchar(5);
            CREATE TABLE {Table} (
              id int PRIMARY KEY, i int4, b int8, n numeric(10, 2), r real, d double precision, flag bool, t text,
              v varchar(5), c char(3), ci reader_tests.citext, lvl reader_tests.tn_level, amount reader_tests.tn_amount,
              code reader_tests.tn_code, tags int4[], doc jsonb, uid uuid, day date, clock time, at timestamp,
              atz timestamptz, span interval, raw bytea, pair reader_tests.tn_pair, geom geometry(Point, 3857));
            INSERT INTO {Table} (id, geom) VALUES (1, 'SRID=3857;POINT(1 1)');
            """
        );
    }

    /// <summary>The type of each column as PostgreSQL names it: its own name, the written form, and under a domain.</summary>
    private static async Task<string[]> TypeNamesAsync()
    {
        var names = await ReaderDatabase.ListAsync<string>(
            $"""
            SELECT DISTINCT n FROM pg_attribute a
            JOIN pg_type t ON t.oid = a.atttypid
            LEFT JOIN pg_type bt ON bt.oid = t.typbasetype
            CROSS JOIN LATERAL (VALUES (t.typname::text), (format_type(a.atttypid, a.atttypmod)), (bt.typname::text),
                                       (format_type(t.typbasetype, t.typtypmod))) AS x (n)
            WHERE a.attrelid = '{Table}'::regclass AND a.attnum > 0 AND NOT a.attisdropped AND n IS NOT NULL
            """
        );
        // "text" is a word of the texts too: "only text can be compared with Like".
        return [.. names.Where(name => name != "text")];
    }

    private static IEnumerable<RowFilter> Conditions(string column)
    {
        foreach (var value in _values)
        {
            yield return new Compare(column, CompareOperator.Equal, value);
            yield return new Compare(column, CompareOperator.Greater, value);
            yield return new AnyOf(column, [1L, value]);
            yield return new Not(new Compare(column, CompareOperator.NotEqual, value));
        }

        yield return new Like(column, "a%", MatchCase: false);
        yield return new Like(column, "a\\", MatchCase: true);
    }

    [Fact]
    public async Task No_text_for_a_request_names_a_type_of_the_database()
    {
        await CreateAsync();
        var types = await TypeNamesAsync();
        await using var asked = await Asked.StartAsync(Layers.Layer(Table));
        var columns = await ReaderDatabase.ListAsync<string>(
            $"SELECT attname::text FROM pg_attribute WHERE attrelid = '{Table}'::regclass AND attnum > 0 AND NOT attisdropped"
        );

        var texts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in columns)
        {
            foreach (var condition in Conditions(column))
            {
                var error = await Record.ExceptionAsync(async () =>
                    await Features.ReadAsync(asked.Source, asked.Page(condition))
                );
                if (error is MapvoltException { Kind: ErrorKind.InvalidParameter } refused)
                {
                    texts.Add(refused.Message);
                }
                else
                {
                    Assert.Null(error);
                }
            }
        }

        Assert.Contains(
            "A condition is not valid: column lvl has no order, so it can only be equal or not equal, or one of a list.",
            texts
        );
        Assert.True(texts.Count > 40, $"only {texts.Count} texts");
        foreach (var text in texts)
        {
            foreach (var type in types)
            {
                Assert.False(
                    Regex.IsMatch(text, $@"(?<![\w]){Regex.Escape(type)}(?![\w])", RegexOptions.IgnoreCase),
                    $"\"{text}\" names the type {type}"
                );
            }
        }
    }

    /// <summary>The same conditions in the filter of the layer: the operator is told the type, which helps him.</summary>
    [Theory]
    [InlineData("lvl", "tn_level")]
    [InlineData("tags", "_int4")]
    [InlineData("i", "int4")]
    public async Task The_operator_is_told_the_type_of_the_database(string column, string type)
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var filter =
            column == "i"
                ? new Compare(column, CompareOperator.Equal, "x")
                : (RowFilter)new Compare(column, CompareOperator.Greater, "x");

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources
                .Get("city")
                .InspectAsync(Layers.Layer(Table, filter: filter), TestContext.Current.CancellationToken)
        );

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Contains(type, error.Message, StringComparison.Ordinal);
    }
}
