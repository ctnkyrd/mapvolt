using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Values whose meaning .NET and PostgreSQL could see differently, for layer filters and requests alike. Every answer
/// is compared with the one of PostgreSQL for the same value as a text. Requests: see also RequestFilterTests.
/// </summary>
public sealed class FilterValueTests
{
    private const string Table = "reader_tests.values";

    private static readonly (CompareOperator Operator, string Sql)[] _operators =
    [
        (CompareOperator.Equal, "="),
        (CompareOperator.NotEqual, "<>"),
        (CompareOperator.Greater, ">"),
        (CompareOperator.Less, "<"),
    ];

    private static async Task CreateAsync()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Table};
            CREATE TABLE {Table} (id int PRIMARY KEY, fixed char(3), single real, cost numeric, geom geometry(Point, 3857));
            INSERT INTO {Table} VALUES
              (1, 'AB', 1.5, 0.1234567890123456789012345678901, 'SRID=3857;POINT(1 1)'),
              (2, 'AB ', 'Infinity', 0, 'SRID=3857;POINT(2 2)'),
              (3, 'ABC', 0, 1e-30, 'SRID=3857;POINT(3 3)'),
              (4, ' AB', '-Infinity', 100000000000000000000000000001, 'SRID=3857;POINT(4 4)'),
              (5, NULL, NULL, 0.1234567890123456789012345678, 'SRID=3857;POINT(5 5)');
            """
        );
    }

    /// <summary>The value with the operator, as a filter of the layer and as a request, against PostgreSQL.</summary>
    private static async Task SameAsync(string column, object value, string literal)
    {
        foreach (var (compare, sql) in _operators)
        {
            var filter = new Compare(column, compare, value);
            var expected = string.Join(
                ' ',
                await ReaderDatabase.ListAsync<int>(
                    $"SELECT id FROM {Table} WHERE {column} {sql} {literal} ORDER BY id"
                )
            );
            await using var asked = await Asked.StartAsync(Layers.Layer(Table));
            await using var layer = await Asked.StartAsync(Layers.Layer(Table, filter: filter));

            Assert.True(expected == await asked.IdsAsync(filter), $"request {column} {sql} {literal}");
            Assert.True(expected == await layer.IdsAsync(), $"layer {column} {sql} {literal}");
        }
    }

    /// <summary>Spaces at the end of char(n) count for nothing, also in the value: "AB " is 'AB'.</summary>
    [Theory]
    [InlineData("AB ")]
    [InlineData("AB")]
    [InlineData(" AB")]
    [InlineData("ABC")]
    public async Task A_value_for_char_n_compares_as_char_n(string value)
    {
        await CreateAsync();

        await SameAsync("fixed", value, $"'{value}'::bpchar");
        await using var asked = await Asked.StartAsync(Layers.Layer(Table));
        var expected = await ReaderDatabase.ListAsync<int>(
            $"SELECT id FROM {Table} WHERE fixed IN ('{value}'::bpchar, 'X'::bpchar) ORDER BY id"
        );
        Assert.Equal(string.Join(' ', expected), await asked.IdsAsync(new AnyOf("fixed", [value, "X"])));
    }

    [Theory]
    [InlineData(1.5, "1.5")]
    [InlineData(0.0, "0")]
    [InlineData("3.4028234e38", "'3.4028234e38'")]
    public async Task A_value_for_real_compares_as_real(object value, string literal)
    {
        await CreateAsync();

        await SameAsync("single", value, $"{literal}::real");
    }

    /// <summary>As a real, 1e39 would be infinity and 1e-50 would be 0: they would find other rows.</summary>
    [Theory]
    [InlineData(1e39)]
    [InlineData(-1e39)]
    [InlineData("1e39")]
    [InlineData(1e-50)]
    [InlineData("1e-50")]
    public async Task A_value_that_a_real_cannot_hold_is_refused(object value)
    {
        await CreateAsync();

        await RefusedAsync("single", value);
    }

    /// <summary>The exact numbers, with all their digits. 28 digits are what a decimal holds.</summary>
    [Theory]
    [InlineData("0.1234567890123456789012345678")]
    [InlineData("0")]
    [InlineData("0.000")]
    [InlineData("1e-28")]
    [InlineData("-5")]
    public async Task A_value_for_numeric_compares_exactly(string value)
    {
        await CreateAsync();

        await SameAsync("cost", value, $"{value}::numeric");
    }

    /// <summary>A decimal would round them without a word: the first to 28 digits, the second to 0.</summary>
    [Theory]
    [InlineData("0.1234567890123456789012345678901")]
    [InlineData("1e-30")]
    [InlineData("100000000000000000000000000001")]
    public async Task A_text_for_numeric_that_a_decimal_would_round_is_refused(string value)
    {
        await CreateAsync();

        await RefusedAsync("cost", value);
    }

    /// <summary>In a request and as the filter of a layer, where the inspection finds it.</summary>
    private static async Task RefusedAsync(string column, object value)
    {
        await using var asked = await Asked.StartAsync(Layers.Layer(Table));
        foreach (var compare in new[] { CompareOperator.Equal, CompareOperator.NotEqual })
        {
            await asked.FailsAsync(ErrorKind.InvalidParameter, new Compare(column, compare, value));
            await asked.FailsAsync(ErrorKind.InvalidParameter, new AnyOf(column, [value]));

            await using var sources = ReaderDatabase.Sources();
            var layer = Layers.Layer(Table, filter: new Compare(column, compare, value));
            var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
                await sources.Get("city").InspectAsync(layer, TestContext.Current.CancellationToken)
            );
            Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
            Assert.Contains($"does not fit column {column}", error.Message, StringComparison.Ordinal);
        }
    }
}
