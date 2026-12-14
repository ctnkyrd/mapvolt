using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The same as <see cref="DroppedColumnTests"/> for pages and their number. Here the loss would be worse: in the place of
/// a published column that went away a page would show the whole row, also the columns that nobody published.
/// </summary>
public sealed class DroppedFeatureColumnTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Columns => DroppedColumnTests.Columns;

    [Theory]
    [MemberData(nameof(Columns))]
    public Task A_page_whose_published_column_went_away_is_an_error(string column) =>
        CheckAsync(column, isKey: false, isFilter: false, (layer, facts) => Features.Page(layer, facts, [column]));

    [Theory]
    [MemberData(nameof(Columns))]
    public Task A_page_whose_key_went_away_is_an_error(string column) =>
        CheckAsync(column, isKey: true, isFilter: false, (layer, facts) => Features.Page(layer, facts, ["id"]));

    [Theory]
    [MemberData(nameof(Columns))]
    public Task A_page_whose_filter_lost_its_column_is_an_error(string column) =>
        CheckAsync(column, isKey: false, isFilter: true, (layer, facts) => Features.Page(layer, facts, ["id"]));

    [Theory]
    [MemberData(nameof(Columns))]
    public Task A_number_whose_filter_lost_its_column_is_an_error(string column) =>
        CheckAsync(column, isKey: false, isFilter: true, (layer, facts) => Features.Count(layer, facts));

    private static async Task CheckAsync(
        string column,
        bool isKey,
        bool isFilter,
        Func<LayerDefinition, LayerFacts, LayerQuery> ask
    )
    {
        var layer = await DroppedColumnTests.CreateAsync(column, isKey, isFilter);
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var query = ask(layer, await source.InspectAsync(layer, Ct));
        Assert.NotEmpty((await Features.ReadAsync(source, query)).Rows);

        await DroppedColumnTests.DropAsync(column);
        await AssertHasChangedAsync(source, query);
    }

    /// <summary>The functions for a date do not exist for a text. That is no reason to ask for PostGIS.</summary>
    [Fact]
    public async Task A_column_with_another_type_is_a_table_that_has_changed()
    {
        var layer = await DroppedColumnTests.CreateAsync("built", isKey: false, isFilter: false);
        await ReaderDatabase.RunAsync(
            $"ALTER TABLE {layer.Table} DROP COLUMN built, ADD COLUMN built date DEFAULT '2026-12-14'"
        );
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var query = Features.Page(layer, await source.InspectAsync(layer, Ct), ["built"]);
        Assert.Equal("2026-12-14", (await Features.ReadAsync(source, query)).Rows[0].Values[1]);

        await ReaderDatabase.RunAsync(
            $"ALTER TABLE {layer.Table} ALTER COLUMN built DROP DEFAULT, ALTER COLUMN built TYPE text"
        );
        await AssertHasChangedAsync(source, query);
    }

    private static async Task AssertHasChangedAsync(IVectorSource source, LayerQuery query)
    {
        Features.Answer? answer = null;
        var error = await Record.ExceptionAsync(async () => answer = await Features.ReadAsync(source, query));

        Assert.True(
            answer is null,
            $"the answer came: {string.Join(", ", answer?.Rows.SelectMany(r => r.Values) ?? [])}"
        );
        Assert.Contains("the table has changed", Assert.IsType<MapvoltException>(error).Message);
    }
}
