using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>The order of the rows, and the part of them that a page holds.</summary>
public sealed class FeaturePageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IEnumerable<string> Numbers(int first, int count) =>
        Enumerable.Range(first, count).Select(i => $"{i}");

    /// <summary>Numbers from 1 to 10,000, stored in another order. As texts, 10 would come before 2.</summary>
    private static async Task<LayerDefinition> CreateNumbersAsync()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            CREATE TABLE IF NOT EXISTS reader_tests.page_numbers (id int PRIMARY KEY, name text, geom geometry(Point, 3857));
            INSERT INTO reader_tests.page_numbers
              SELECT i, 'n' || i, ST_SetSRID(ST_MakePoint(i, -i), 3857) FROM generate_series(1, 10000) i ORDER BY md5(i::text)
              ON CONFLICT DO NOTHING;
            ANALYZE reader_tests.page_numbers;
            """
        );
        return Layers.Layer("reader_tests.page_numbers");
    }

    [Fact]
    public async Task Numbers_are_ordered_as_numbers()
    {
        var answer = await Features.ReadAsync(await CreateNumbersAsync(), ["id", "name"], count: 1000, start: 1000);

        Assert.Equal(Numbers(1001, 1000), answer.Column(0));
        Assert.Equal(answer.Column(0), answer.Column(1));
        Assert.Equal(answer.Column(0).Select(id => "n" + id), answer.Column(2));
    }

    [Fact]
    public async Task Pages_one_after_the_other_have_every_row_once()
    {
        var layer = await CreateNumbersAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var facts = await source.InspectAsync(layer, Ct);
        var seen = new List<string?>();
        var sizes = new List<int>();
        for (var start = 0; start <= 12_000; start += 3000)
        {
            var page = await Features.ReadAsync(source, Features.Page(layer, facts, [], 3000, start));
            sizes.Add(page.Rows.Count);
            seen.AddRange(page.Column(0));
        }

        Assert.Equal([3000, 3000, 3000, 1000, 0], sizes);
        Assert.Equal(Numbers(1, 10_000), seen);
    }

    /// <summary>A start beyond the end is an empty page, also where the number does not fit into 32 bits.</summary>
    [Theory]
    [InlineData(1, 9_999L, 1)]
    [InlineData(2, 9_999L, 1)]
    [InlineData(1, 10_000L, 0)]
    [InlineData(100_000, 3_000_000_000L, 0)]
    [InlineData(0, 0L, 0)]
    [InlineData(100_000, 0L, 10_000)]
    public async Task A_page_has_the_rows_that_are_there(int count, long start, int rows)
    {
        var answer = await Features.ReadAsync(await CreateNumbersAsync(), [], count, start);

        Assert.Equal(rows, answer.Rows.Count);
    }

    /// <summary>The letters in the order of the Turkish alphabet. By their codes ç, ğ, ı and ş would come last.</summary>
    [Fact]
    public async Task Text_is_ordered_as_its_column_says()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.letters;
            CREATE TABLE reader_tests.letters (code text COLLATE "tr-x-icu" PRIMARY KEY, geom geometry(Point, 3857));
            INSERT INTO reader_tests.letters SELECT unnest(ARRAY['ş','z','ı','c','ü','i','ğ','s','ö','h','ç','o','g','u','d']);
            """
        );

        var answer = await Features.ReadAsync(Layers.Layer("reader_tests.letters"), []);

        Assert.Equal(["c", "ç", "d", "g", "ğ", "h", "ı", "i", "o", "ö", "s", "ş", "u", "ü", "z"], answer.Column(0));
    }

    [Fact]
    public async Task A_key_of_two_columns_is_ordered_by_the_first_then_by_the_second()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.two_keys;
            CREATE TABLE reader_tests.two_keys (a int, b bigint, geom geometry(Point, 3857), PRIMARY KEY (b, a));
            INSERT INTO reader_tests.two_keys VALUES (10, 9), (2, 10), (-1, 5), (2, 9), (10, -3);
            """
        );

        var answer = await Features.ReadAsync(Layers.Layer("reader_tests.two_keys", key: ["a", "b"]), ["a"]);

        Assert.Equal(
            [
                ["-1", "5", "-1"],
                ["2", "9", "2"],
                ["2", "10", "2"],
                ["10", "-3", "10"],
                ["10", "9", "10"],
            ],
            answer.Rows.Select(row => row.Values)
        );
    }

    /// <summary>
    /// No query without a limit. And a page that continues behind a key is not built yet: whoever asks for it must
    /// not get the first page.
    /// </summary>
    [Fact]
    public async Task A_page_that_cannot_be_read_as_asked_is_an_error()
    {
        var layer = await CreateNumbersAsync();
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var good = Features.Page(layer, await source.InspectAsync(layer, Ct), [], count: 2);
        Assert.Equal(["1", "2"], (await Features.ReadAsync(source, good)).Column(0));

        foreach (var page in new[] { null, new PageRange(2, 0, ["5"]) })
        {
            await Assert.ThrowsAnyAsync<Exception>(() => Features.ReadAsync(source, good with { Page = page }));
        }
    }
}
