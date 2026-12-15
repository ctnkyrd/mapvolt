using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Dates and times at the edges of what .NET can hold. The driver takes the first and the last of them for -infinity and
/// infinity. Every answer is compared with the one of PostgreSQL for the same value as a text.
/// </summary>
public sealed class FilterEdgeTests
{
    private const string Table = "reader_tests.edges";
    private static readonly LayerDefinition _layer = Layers.Layer(Table, key: ["id"]);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly (CompareOperator Operator, string Sql)[] _operators =
    [
        (CompareOperator.Equal, "="),
        (CompareOperator.NotEqual, "<>"),
        (CompareOperator.Greater, ">"),
        (CompareOperator.GreaterOrEqual, ">="),
        (CompareOperator.Less, "<"),
        (CompareOperator.LessOrEqual, "<="),
    ];

    private static readonly string[] _days =
    [
        "0001-01-01",
        "0001-01-02",
        "1999-12-31",
        "2000-01-01",
        "2026-01-01",
        "9999-12-30",
        "9999-12-31",
    ];

    /// <summary>The seventh digit: PostgreSQL rounds it, and the last one gives the first moment of the year 10000.</summary>
    private static readonly string[] _times =
    [
        "0001-01-01T00:00:00",
        "0001-01-01T00:00:00.0000004",
        "0001-01-01T00:00:00.000001",
        "1999-12-31T23:59:59.9999999",
        "2000-01-01T00:00:00",
        "2026-01-01T12:00:00.1234567",
        "9999-12-31T00:00:00",
        "9999-12-31T23:59:59.999999",
        "9999-12-31T23:59:59.9999994",
        "9999-12-31T23:59:59.9999999",
    ];

    /// <summary>One row for each value and its neighbours, and what .NET cannot hold: infinity, year 10000, before year 1.</summary>
    private static async Task CreateAsync()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            SET TimeZone = 'UTC';
            DROP TABLE IF EXISTS {Table};
            CREATE TABLE {Table} (id int GENERATED ALWAYS AS IDENTITY PRIMARY KEY, day date, at timestamp, atz timestamptz,
                                  geom geometry(Point, 3857) DEFAULT 'SRID=3857;POINT(1 1)');
            INSERT INTO {Table} (day) SELECT v::date + i
              FROM unnest(ARRAY['{string.Join("', '", _days)}']) v, generate_series(-1, 1) i;
            INSERT INTO {Table} (at, atz) SELECT v::timestamp + i * interval '1 microsecond', v::timestamptz + i * interval '1 microsecond'
              FROM unnest(ARRAY['{string.Join("', '", _times)}']) v, generate_series(-1, 1) i;
            INSERT INTO {Table} (day, at, atz) VALUES (NULL, NULL, NULL), ('infinity', 'infinity', 'infinity'),
              ('-infinity', '-infinity', '-infinity'), ('0044-03-15 BC', '0044-03-15 BC', '0044-03-15 BC');
            """
        );
    }

    public static TheoryData<string> Columns => ["day", "at", "atz"];

    [Theory]
    [MemberData(nameof(Columns))]
    public async Task Every_comparison_at_an_edge_is_that_of_PostgreSQL(string column)
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var facts = await source.InspectAsync(_layer, Ct);
        var wrong = new List<string>();
        foreach (var value in column == "day" ? _days : _times)
        {
            foreach (var (compare, sql) in _operators)
            {
                var filter = new Compare(column, compare, value);
                await CompareAsync(source, facts, filter, $"{column} {sql} {Literal(column, value)}", wrong);
            }
        }

        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    [Theory]
    [MemberData(nameof(Columns))]
    public async Task A_list_with_edges_is_that_of_PostgreSQL(string column)
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var facts = await source.InspectAsync(_layer, Ct);
        var wrong = new List<string>();
        var values = column == "day" ? _days : _times;
        foreach (
            var list in (string[][])
                [
                    [values[0]],
                    [values[^1]],
                    [values[0], values[4], values[^1]],
                    values,
                ]
        )
        {
            var sql = $"{column} IN ({string.Join(", ", list.Select(v => Literal(column, v)))})";
            await CompareAsync(source, facts, new AnyOf(column, [.. list]), sql, wrong);
        }

        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    /// <summary>A zone that moves the moment over the edge, and the words of PostgreSQL: an error, never another value.</summary>
    [Theory]
    [InlineData("atz", "9999-12-31T23:30:00-05:00")]
    [InlineData("atz", "0001-01-01T00:30:00+03:00")]
    [InlineData("at", "9999-12-31T23:30:00-05:00")]
    [InlineData("day", "infinity")]
    [InlineData("at", "infinity")]
    [InlineData("atz", "-infinity")]
    [InlineData("day", "10000-01-01")]
    [InlineData("at", "10000-01-01T00:00:00")]
    public async Task What_cannot_be_held_is_refused(string column, string value)
    {
        await CreateAsync();

        foreach (
            var filter in (RowFilter[])
                [new Compare(column, CompareOperator.NotEqual, value), new AnyOf(column, [value])]
        )
        {
            var error = await Assert.ThrowsAsync<MapvoltException>(() =>
                Layers.ReadAsync(_layer with { Filter = filter })
            );

            Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
            Assert.Contains("does not fit column", error.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>The same moment, written with a zone, up to the edge itself.</summary>
    [Theory]
    [InlineData("9999-12-31T18:59:59.999999-05:00")]
    [InlineData("0001-01-01T03:00:00+03:00")]
    public async Task A_zone_that_ends_at_the_edge_counts(string value)
    {
        await CreateAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var facts = await source.InspectAsync(_layer, Ct);
        var wrong = new List<string>();
        foreach (var (compare, sql) in _operators)
        {
            await CompareAsync(source, facts, new Compare("atz", compare, value), $"atz {sql} '{value}'", wrong);
        }

        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    /// <summary>A value without a zone counts as UTC.</summary>
    private static string Literal(string column, string value) =>
        column switch
        {
            "day" => $"'{value}'::date",
            "at" => $"'{value}'::timestamp",
            _ => $"'{value}Z'::timestamptz",
        };

    private static async Task CompareAsync(
        IVectorSource source,
        LayerFacts facts,
        RowFilter filter,
        string sql,
        List<string> wrong
    )
    {
        var layer = _layer with { Filter = filter };
        var expected = string.Join(
            ',',
            await ReaderDatabase.ListAsync<int>($"SELECT id FROM {Table} WHERE {sql} ORDER BY id")
        );
        var map = await Layers.ReadAsync(source, [Layers.Query(layer, facts, Layers.Everything)], ct: Ct);
        var page = await Features.ReadAsync(source, Features.Page(layer, facts, []));
        var count = await Features.ReadAsync(source, Features.Count(layer, facts));

        Check("map", string.Join(',', map.Ids()), expected);
        Check("page", string.Join(',', page.Column(0)), expected);
        var number = expected.Length == 0 ? 0 : expected.Split(',').Length;
        Check("count", count.Rows[0].Values[0]!, number.ToString(System.Globalization.CultureInfo.InvariantCulture));

        void Check(string what, string actual, string right)
        {
            if (actual != right)
            {
                wrong.Add($"{what} {sql}: {actual} and not {right}");
            }
        }
    }
}
