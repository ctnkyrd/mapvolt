using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A layer that clients ask with a condition or a box. Every question goes out as a page and as a number, because both
/// have to mean the same rows.
/// </summary>
internal sealed class Asked(PostGisSources sources, LayerDefinition layer, LayerFacts facts) : IAsyncDisposable
{
    public IVectorSource Source => sources.Get("city");

    public static async Task<Asked> StartAsync(LayerDefinition layer)
    {
        var sources = ReaderDatabase.Sources();
        return new Asked(
            sources,
            layer,
            await sources.Get("city").InspectAsync(layer, TestContext.Current.CancellationToken)
        );
    }

    /// <summary>The same layer and facts with a source that has not seen the table yet, as after a reload.</summary>
    public Asked WithNewSource() => new(ReaderDatabase.Sources(), layer, facts);

    /// <summary>The keys of the rows that come, in their order, with a space between them.</summary>
    public async Task<string> IdsAsync(RowFilter? filter = null, Box? box = null)
    {
        var page = await Features.ReadAsync(Source, Features.Page(layer, facts, [], filter: filter, box: box));
        var number = await Features.ReadAsync(Source, Features.Count(layer, facts, box, filter));
        Assert.Equal($"{page.Rows.Count}", Assert.Single(number.Rows).Values[0]);
        return string.Join(' ', page.Column(0));
    }

    public LayerQuery Page(RowFilter? filter = null, Box? box = null) =>
        Features.Page(layer, facts, [], filter: filter, box: box);

    public LayerQuery Map(Box box, RowFilter[]? conditions = null) =>
        Layers.Query(
            layer,
            facts,
            box,
            conditions: conditions,
            style: conditions is null ? null : Layers.Style(Layers.Rule(0))
        );

    /// <summary>Page and number end with the same error of ours, which shows neither schema nor table.</summary>
    public async Task<MapvoltException> FailsAsync(ErrorKind kind, RowFilter? filter = null, Box? box = null)
    {
        var page = await FailsAsync(kind, Features.Page(layer, facts, [], filter: filter, box: box));
        var number = await FailsAsync(kind, Features.Count(layer, facts, box, filter));
        Assert.Equal(page.Message, number.Message);
        return page;
    }

    public async Task<MapvoltException> FailsAsync(ErrorKind kind, LayerQuery query)
    {
        var rows = -1;
        var error = await Record.ExceptionAsync(async () =>
            rows =
                query.Purpose == QueryPurpose.Map
                    ? (await Layers.ReadAsync(Source, [query], ct: TestContext.Current.CancellationToken)).Rows
                    : (await Features.ReadAsync(Source, query)).Rows.Count
        );

        Assert.True(error is not null, $"{query.Purpose} gave {rows} rows and no error");
        var ours = Assert.IsType<MapvoltException>(error);
        Assert.True(ours.Kind == kind, $"{query.Purpose}: {ours.Kind}, {ours.Message}");
        Assert.DoesNotContain(ReaderDatabase.Schema, ours.Message, StringComparison.Ordinal);
        return ours;
    }

    /// <summary>What everybody is told when the table is not the one that was inspected.</summary>
    public async Task SaysThatTheTableHasChangedAsync(RowFilter? filter = null, Box? box = null)
    {
        var error = await FailsAsync(ErrorKind.SourceUnavailable, filter, box);
        Assert.Contains("the table has changed", error.Message, StringComparison.Ordinal);
    }

    public ValueTask DisposeAsync() => sources.DisposeAsync();
}
