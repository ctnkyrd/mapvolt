using System.Globalization;
using Mapvolt.Core;
using static Mapvolt.Engine.Tests.Pages;

namespace Mapvolt.Engine.Tests;

/// <summary>A chunk is transformed in slices of 16,384 vertices, so that a page can end while the work runs.</summary>
public sealed class FeaturePageSliceTests
{
    private const int Slice = 16_384;

    /// <summary>A vertex with this first number has no place.</summary>
    private const double Lost = -1;

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(Slice, 1)]
    [InlineData(Slice + 1, 2)]
    [InlineData(3 * Slice, 3)]
    public async Task Every_vertex_is_transformed_once(int vertices, int calls)
    {
        using var pages = new Pages();
        pages.Source["a"] = [Line(1, vertices)];
        var called = 0;
        pages.World.Projection.OnTransform = _ => called++;
        var writer = new PageWriter();

        await TextAsync(await pages.ReadAsync(Request(1, crs: FakeProjection.Degrees), writer));

        Assert.Equal(calls, called);
        Assert.Equal(Line(1, vertices).Xy.Select(number => number / 100_000), Assert.Single(writer.Shapes).Xy);
    }

    [Theory]
    [InlineData(1, 0)] // while the chunk is decoded: the projection is not asked at all
    [InlineData(0, 1)] // in the first slice: not asked again
    public async Task A_client_that_leaves_ends_the_work_before_the_next_slice(int whileDecoding, int calls)
    {
        using var pages = new Pages(slots: 1);
        using var client = new CancellationTokenSource();
        pages.Source["a"] = [Line(1, 3 * Slice)];
        var called = 0;
        pages.Source.BeforeDecode = () =>
        {
            if (whileDecoding == 1)
            {
                client.Cancel();
            }
        };
        pages.World.Projection.OnTransform = _ =>
        {
            called++;
            client.Cancel();
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            pages.ReadAsync(Request(1, crs: FakeProjection.Degrees), client: client.Token)
        );

        Assert.Equal(calls, called);
        pages.World.AssertIdle(); // also the only slot and the memory
    }

    /// <summary>Two rows of one slice each and a short third one, so that rows end where slices end.</summary>
    [Theory]
    [InlineData(0, "1", 1)]
    [InlineData(Slice - 1, "1", 1)]
    [InlineData(Slice, "2", 2)]
    [InlineData(Slice + 7, "2", 2)]
    [InlineData((2 * Slice) + 5, "3", 3)]
    public async Task A_vertex_without_a_place_names_its_row_and_ends_the_transforming(
        int vertex,
        string key,
        int calls
    )
    {
        using var pages = new Pages();
        Row[] rows = [Line(1, Slice), Line(2, Slice), Line(3, 10)];
        var (row, at) = vertex < 2 * Slice ? (vertex / Slice, vertex % Slice) : (2, vertex - (2 * Slice));
        rows[row].Xy[2 * at] = Lost;
        rows[2].Xy[^2] = Lost; // a later one does not take the place of the first
        pages.Source["a"] = rows;
        var called = 0;
        pages.World.Projection.OnTransform = _ => called++;
        pages.World.Projection.HasNoPlace = (x, _) => x == Lost;

        var error = await pages.ErrorAsync<UnwritableFeatureException>(Request(3, crs: FakeProjection.Degrees));

        Assert.Equal([key], error.Key);
        Assert.Equal(calls, called);
    }

    /// <summary>The row after the page is read but not written, so what it holds is no error.</summary>
    [Fact]
    public async Task A_vertex_without_a_place_after_the_page_leaves_the_page_whole()
    {
        using var pages = new Pages();
        Row[] rows = [Line(1, Slice - 1), Line(2, 2 * Slice)];
        rows[1].Xy[0] = Lost; // the last vertex of the first slice
        pages.Source["a"] = rows;
        var called = 0;
        pages.World.Projection.OnTransform = _ => called++;
        pages.World.Projection.HasNoPlace = (x, _) => x == Lost;
        var writer = new PageWriter();

        await TextAsync(await pages.ReadAsync(Request(1, crs: FakeProjection.Degrees), writer));

        Assert.Equal(1, called);
        Assert.Equal(rows[0].Xy.Select(number => number / 100_000), Assert.Single(writer.Shapes).Xy);
    }

    /// <summary>A line whose numbers are all different, so that a vertex in the wrong place shows.</summary>
    private static Row Line(int key, int vertices) =>
        new(
            (UInt128)key,
            0,
            GeometryKind.Line,
            [.. Enumerable.Range(0, 2 * vertices).Select(i => (double)(100_000 * key + i))]
        )
        {
            Values = [key.ToString(CultureInfo.InvariantCulture)],
        };
}
