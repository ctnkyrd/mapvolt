using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Names that are hard to write in SQL, columns that go away, and keys that have no order.</summary>
public sealed class FeatureColumnTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Strange_names_give_the_values_of_their_own_column()
    {
        string[] names = ["t", "ID", "id", "a \"q\" b", " x", "Şehir İ", "select", "a.b", "$1", "{0}", "text", "*"];
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.t;
            CREATE TABLE reader_tests.t ({string.Join(", ", names.Select(n => Quoted(n) + " text"))},
                                         geom geometry(Point, 3857), PRIMARY KEY (t, id));
            INSERT INTO reader_tests.t
              SELECT {string.Join(", ", names.Select((_, i) => $"'v{i} ' || r"))}, NULL FROM generate_series(1, 2) r;
            """
        );

        var answer = await Features.ReadAsync(Layers.Layer("reader_tests.t"), names);

        Assert.Equal(
            new[] { 1, 2 }.Select(r =>
                string.Join("|", [$"v0 {r}", $"v2 {r}", .. names.Select((_, i) => $"v{i} {r}")])
            ),
            answer.Rows.Select(row => string.Join("|", row.Values))
        );
    }

    /// <summary>
    /// A bare name that is no column can mean the alias, and then it is the whole row: the page would show every column of
    /// the table in place of one, also those that the layer does not publish.
    /// </summary>
    [Theory]
    [InlineData("t")]
    [InlineData("gone")]
    [InlineData("note")]
    public async Task A_column_that_went_away_is_an_error_and_shows_no_other_column(string column)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.gone;
            CREATE TABLE reader_tests.gone (id int PRIMARY KEY, {column} text, secret text, geom geometry(Point, 3857));
            INSERT INTO reader_tests.gone VALUES (1, 'a', 'nobody may see this', NULL);
            """
        );
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Layers.Layer("reader_tests.gone", properties: [column]);
        var query = Features.Page(layer, await source.InspectAsync(layer, Ct), [column]);
        Assert.Equal(["1", "a"], Assert.Single((await Features.ReadAsync(source, query)).Rows).Values);

        await ReaderDatabase.RunAsync($"ALTER TABLE reader_tests.gone DROP COLUMN {column}");
        Features.Answer? answer = null;
        var error = await Record.ExceptionAsync(async () => answer = await Features.ReadAsync(source, query));

        Assert.True(answer is null, $"the page came, with the value: {answer?.Rows[0].Values[1]}");
        Assert.Contains("the table has changed", Assert.IsType<MapvoltException>(error).Message);
    }

    /// <summary>
    /// The same rule as for json: PostgreSQL has no order for these types, so every page would fail. A map needs no order
    /// and goes on.
    /// </summary>
    [Theory]
    [InlineData("xml", "<a/>")]
    [InlineData("point", "(1,2)")]
    [InlineData("json[]", "{}")]
    [InlineData("xid", "5")]
    [InlineData("reader_tests.with_json", "(1,{})")]
    public async Task A_key_whose_type_has_no_order_is_no_key(string type, string value)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.unordered;
            DROP TYPE IF EXISTS reader_tests.with_json;
            CREATE TYPE reader_tests.with_json AS (a int, b json);
            CREATE TABLE reader_tests.unordered (id int, code {type}, geom geometry(Point, 3857));
            INSERT INTO reader_tests.unordered VALUES (1, '{value}', 'SRID=3857;POINT(1 2)');
            """
        );
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var layer = Layers.Layer("reader_tests.unordered", key: ["id", "code"]);

        var facts = await source.InspectAsync(layer, Ct);

        Assert.Empty(facts.Key);
        Assert.Contains(facts.Warnings, w =>
            w.Contains("code", StringComparison.Ordinal) && w.Contains("WFS", StringComparison.Ordinal)
        );
        Assert.Equal(1, (await Layers.ReadAsync(layer, box: Layers.Everything)).Rows);
    }

    /// <summary>Types that are rare as a key and do have an order. No rule about the order may take them away.</summary>
    [Theory]
    [InlineData("jsonb[]", "{}")]
    [InlineData("int4range", "[1,5)")]
    [InlineData("bit(3)", "101")]
    [InlineData("reader_tests.with_text", "(1,a)")]
    [InlineData("reader_tests.level", "high")]
    [InlineData("reader_tests.short_code", "x1")]
    public async Task A_rare_key_with_an_order_stays_a_key(string type, string value)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.ordered;
            DROP TYPE IF EXISTS reader_tests.with_text, reader_tests.level;
            DROP DOMAIN IF EXISTS reader_tests.short_code;
            CREATE TYPE reader_tests.with_text AS (a int, b text);
            CREATE TYPE reader_tests.level AS ENUM ('low', 'high');
            CREATE DOMAIN reader_tests.short_code AS varchar(5);
            CREATE TABLE reader_tests.ordered (code {type} PRIMARY KEY, geom geometry(Point, 3857));
            INSERT INTO reader_tests.ordered VALUES ('{value}', NULL);
            """
        );

        var answer = await Features.ReadAsync(Layers.Layer("reader_tests.ordered"), []);

        Assert.Equal([value], answer.Column(0));
    }

    /// <summary>Section 10, Identity: the warning says that pages can repeat or skip rows with equal keys.</summary>
    [Fact]
    public async Task The_warning_about_a_key_that_is_not_unique_says_what_happens_to_pages()
    {
        TestDatabase.ConnectionString();
        await using var sources = ReaderDatabase.Sources();

        var facts = await sources.Get("city").InspectAsync(Layers.Layer("reader_tests.roads", key: ["lanes"]), Ct);

        var warning = Assert.Single(facts.Warnings, w => w.Contains("(lanes)", StringComparison.Ordinal));
        Assert.Contains("repeat or skip", warning, StringComparison.Ordinal);
    }

    private static string Quoted(string name) => $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
}
