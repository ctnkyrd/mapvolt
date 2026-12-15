using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The text of every type, as section 10 of the specification says, whatever the settings of the user are. The
/// expected texts are written down from the specification, XML Schema part 2 and the manual of PostgreSQL 17.
/// </summary>
public sealed class FeatureValueTests
{
    private const string Letters = "ğüşıöç İĞÜŞIÖÇ 😀 <&\"' \\ \t\n";
    private const string Digits = "12345678901234567890.123456789012345678901234567890";

    /// <summary>120 bytes: the function of PostgreSQL puts a line break behind 76 characters.</summary>
    private static readonly byte[] _photo = [.. Enumerable.Range(0, 120).Select(i => (byte)(i * 37))];

    /// <summary>Type of the column, value as SQL, expected text. Null: the value counts as NULL.</summary>
    private static readonly (string Type, string Sql, string? Text)[] _written =
    [
        ("boolean", "true", "true"),
        ("boolean", "false", "false"),
        ("smallint", "-32768", "-32768"),
        ("integer", "2147483647", "2147483647"),
        ("bigint", "-9223372036854775808", "-9223372036854775808"),
        ("numeric", Digits, Digits),
        ("numeric(8, 2)", "1.1", "1.10"),
        ("real", "0.1", "0.1"),
        ("real", "16777216", "1.6777216e+07"),
        ("double precision", "0.1::float8 + 0.2::float8", "0.30000000000000004"),
        ("double precision", "1e300", "1e+300"),
        // The two formats write these in different ways, so the writers decide.
        ("double precision", "'NaN'", "NaN"),
        ("double precision", "'-Infinity'", "-Infinity"),
        ("numeric", "'NaN'", "NaN"),
        ("text", $"'{Letters.Replace("'", "''", StringComparison.Ordinal)}'", Letters),
        ("text", "''", ""),
        ("varchar(10)", "'İzmir'", "İzmir"),
        ("uuid", "'A0EEBC99-9C0B-4EF8-BB6D-6BB9BD380A11'", "a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11"),
        ("reader_tests.door", "'yarı açık'", "yarı açık"),
        ("inet", "'10.1.2.3/16'", "10.1.2.3/16"),
        ("date", "'2026-12-04'", "2026-12-04"),
        ("date", "'0001-01-01'", "0001-01-01"),
        ("date", "'12026-01-02'", "12026-01-02"),
        ("date", "'0001-12-31 BC'", null),
        ("date", "'infinity'", null),
        ("date", "'-infinity'", null),
        ("time", "'08:05:09'", "08:05:09"),
        ("time", "'08:05:09.5'", "08:05:09.5"),
        ("timestamp", "'2026-12-04 08:05:09'", "2026-12-04T08:05:09"),
        ("timestamp", "'2026-12-04 08:05:09.123456'", "2026-12-04T08:05:09.123456"),
        ("timestamp", "'0001-01-01 00:00'", "0001-01-01T00:00:00"),
        ("timestamp", "'0044-03-15 12:00 BC'", null),
        ("timestamp", "'infinity'", null),
        ("timestamptz", "'2026-12-04 01:05:09.25+03'", "2026-12-03T22:05:09.25Z"),
        // The first second of year 1 and the one before it, in UTC. A time zone must not move the border.
        ("timestamptz", "'0001-01-01 00:00:00+00'", "0001-01-01T00:00:00Z"),
        ("timestamptz", "'0001-12-31 23:59:59+00 BC'", null),
        ("timestamptz", "'infinity'", null),
        ("timestamptz", "'-infinity'", null),
        ("interval", "'-1-2 +3 -4:05:06'", "P-1Y-2M3DT-4H-5M-6S"), // table 8.18 of the manual
        ("interval", "'1 day 1.5 seconds'", "P1DT1.5S"),
        ("interval", "'0'", "PT0S"),
        ("json", "'{\"b\" : 1,  \"a\":[true,null]}'", "{\"b\" : 1,  \"a\":[true,null]}"),
        ("jsonb", "'{\"b\" : 1,  \"a\":[true,null]}'", "{\"a\": [true, null], \"b\": 1}"),
        ("bytea", $"'\\x{Convert.ToHexStringLower(_photo)}'", Convert.ToBase64String(_photo)),
        ("bytea", "''", ""),
        ("integer[]", "'{1,NULL,3}'", "{1,NULL,3}"),
        ("text[]", "ARRAY['a', 'b c', '']", "{a,\"b c\",\"\"}"),
        ("date[]", "ARRAY['2026-12-04'::date]", "{2026-12-04}"),
        ("int4range", "'[1,5)'", "[1,5)"),
        ("reader_tests.pair", "ROW(1, 'a b')", "(1,\"a b\")"),
    ];

    /// <summary>The same for a column of the key: a text from which the database can read the same value again.</summary>
    private static readonly (string Type, string Sql, string Text, string ReadAgain)[] _keys =
    [
        ("integer", "-5", "-5", "$::integer"),
        ("text", "'a.b ''İ'", "a.b 'İ", "$"),
        ("numeric", "1.10", "1.10", "$::numeric"),
        ("uuid", "'a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11'", "a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11", "$::uuid"),
        ("date", "'2026-12-04'", "2026-12-04", "$::date"),
        ("date", "'infinity'", "infinity", "$::date"),
        ("date", "'0044-03-15 BC'", "0044-03-15 BC", "$::date"),
        ("timestamp", "'2026-12-04 08:05:09'", "2026-12-04 08:05:09", "$::timestamp"),
        ("timestamptz", "'2026-12-04 01:05:09+03'", "2026-12-03 22:05:09", "$::timestamp AT TIME ZONE 'UTC'"),
        ("timestamptz", "'infinity'", "infinity", "$::timestamp AT TIME ZONE 'UTC'"),
        ("timestamptz", "'-infinity'", "-infinity", "$::timestamp AT TIME ZONE 'UTC'"),
        ("timestamptz", "'0044-03-15 12:00+00 BC'", "0044-03-15 12:00:00 BC", "$::timestamp AT TIME ZONE 'UTC'"),
    ];

    /// <summary>The user of the tests, then two whose settings differ, east and west of Greenwich.</summary>
    public static readonly TheoryData<string?> Zones = new(null, "Asia/Kolkata", "America/New_York");

    private static async Task CreateAsync(IEnumerable<(string Type, string Sql)> columns)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.types;
            DROP TYPE IF EXISTS reader_tests.door, reader_tests.pair;
            CREATE TYPE reader_tests.door AS ENUM ('kapalı', 'yarı açık');
            CREATE TYPE reader_tests.pair AS (a int, b text);
            CREATE TABLE reader_tests.types (id int PRIMARY KEY,
              {string.Join(", ", columns.Select((c, i) => $"c{i} {c.Type}"))}, geom geometry(Point, 3857));
            INSERT INTO reader_tests.types VALUES (1, {string.Join(", ", columns.Select(c => c.Sql))}, NULL);
            INSERT INTO reader_tests.types (id) VALUES (2);
            """
        );
    }

    [Theory]
    [MemberData(nameof(Zones))]
    public async Task Every_type_has_its_exact_text_for_every_user(string? zone)
    {
        await CreateAsync(_written.Select(c => (c.Type, c.Sql)));
        await using var role = zone is null ? null : await ForeignRole.CreateAsync(zone);

        var answer = await Features.ReadAsync(
            Layers.Layer("reader_tests.types"),
            [.. _written.Select((_, i) => $"c{i}")],
            connection: role?.Connection
        );

        Assert.Equal(2, answer.Rows.Count);
        Assert.Equal(
            _written.Select(c => $"{c.Type} {c.Sql}: {c.Text ?? "NULL"}"),
            _written.Select((c, i) => $"{c.Type} {c.Sql}: {answer.Rows[0].Values[i + 1] ?? "NULL"}")
        );
        // The second row has no values at all. An empty text in the first row is one.
        Assert.All(answer.Rows[1].Values.Skip(1), Assert.Null);
        Assert.Equal(_written.Count(c => c.Text is ""), answer.Rows[0].Values.Count(value => value is ""));
    }

    [Theory]
    [MemberData(nameof(Zones))]
    public async Task A_key_has_a_text_from_which_the_database_finds_the_row_again(string? zone)
    {
        await CreateAsync(_keys.Select(c => (c.Type, c.Sql)));
        await ReaderDatabase.RunAsync("DELETE FROM reader_tests.types WHERE id = 2");
        await using var role = zone is null ? null : await ForeignRole.CreateAsync(zone);

        for (var i = 0; i < _keys.Length; i++)
        {
            var (type, sql, text, readAgain) = _keys[i];
            var answer = await Features.ReadAsync(
                Layers.Layer("reader_tests.types", key: [$"c{i}"]),
                [],
                connection: role?.Connection
            );

            var key = Assert.Single(Assert.Single(answer.Rows).Values);
            Assert.Equal($"{type} {sql}: {text}", $"{type} {sql}: {key}");
            var literal = $"'{key!.Replace("'", "''", StringComparison.Ordinal)}'::text";
            var found = await ReaderDatabase.ListAsync<long>(
                $"SELECT count(*) FROM reader_tests.types WHERE c{i} = ({readAgain.Replace("$", literal, StringComparison.Ordinal)})"
            );
            Assert.Equal((type, 1), (type, found[0]));
        }
    }

    /// <summary>Rows with an open end are common. As a key the end has a text, as a property it has no value.</summary>
    [Fact]
    public async Task A_column_of_the_key_that_is_also_written_comes_in_both_forms()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.validity;
            CREATE TABLE reader_tests.validity (id int, valid_to timestamptz, note text, geom geometry(Point, 3857),
                                                PRIMARY KEY (id, valid_to));
            INSERT INTO reader_tests.validity VALUES
              (10, 'infinity', 'now', NULL), (9, 'infinity', 'other', NULL), (10, '2026-01-01 00:00+03', 'old', NULL),
              (10, '0044-03-15 12:00+00 BC', 'oldest', NULL);
            """
        );

        var answer = await Features.ReadAsync(Layers.Layer("reader_tests.validity"), ["valid_to", "note"]);

        Assert.Equal(
            [
                ["9", "infinity", null, "other"],
                ["10", "0044-03-15 12:00:00 BC", null, "oldest"],
                ["10", "2025-12-31 21:00:00", "2025-12-31T21:00:00Z", "old"],
                ["10", "infinity", null, "now"],
            ],
            answer.Rows.Select(row => row.Values)
        );
    }
}
