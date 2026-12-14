using Mapvolt.Core;
using static Mapvolt.Engine.Tests.Pages;

namespace Mapvolt.Engine.Tests;

/// <summary>Rows that cannot be written, sources that break their word, and errors of others.</summary>
public sealed class FeaturePageErrorTests
{
    public enum Place
    {
        Source,
        Decoder,
        Projection,
        Batch,
        End,
        Head,
    }

    public static readonly TheoryData<Place> Places = [.. Enum.GetValues<Place>()];

    private static readonly MapvoltException _error = new(ErrorKind.SourceUnavailable, "The database does not answer.");

    // ---- rows that cannot be written

    /// <summary>A page of 6 rows. With chunks of 3 the extra row is alone, with 4 it is the last of its chunk.</summary>
    [Theory]
    [InlineData(new[] { 1 }, "1")]
    [InlineData(new[] { 6 }, "6")]
    [InlineData(new[] { 2, 3, 5 }, "2")]
    [InlineData(new[] { 6, 7 }, "6")]
    [InlineData(new[] { 7 }, null)]
    [InlineData(new[] { 8 }, null)]
    public async Task The_first_row_without_a_usable_shape_ends_the_page(int[] surfaces, string? key)
    {
        foreach (var chunk in new[] { 1, 3, 4, 1_024 })
        {
            using var pages = new Pages();
            pages.Source["a"] = [.. Points(8).Select((row, i) => row with { IsSurface = surfaces.Contains(i + 1) })];
            pages.Source.ChunkRows = chunk;

            if (key is null)
            {
                Assert.StartsWith("head 6 True\n", await pages.TextAsync(Request(6)), StringComparison.Ordinal);
                continue;
            }
            var error = await pages.ErrorAsync<UnwritableFeatureException>(Request(6));
            Assert.Equal([key], error.Key);
            Assert.False(error.HasNoPlace);
        }
    }

    /// <summary>The projection names only a vertex. Each one of all shapes fails once, also those of the extra row.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(1_024)]
    public async Task A_vertex_without_a_place_names_its_row(int chunk)
    {
        Shape[][] shapes =
        [
            [
                new(
                    GeometryKind.Point,
                    [
                        [1],
                    ]
                ),
            ],
            [
                new(
                    GeometryKind.Point,
                    [
                        [1],
                        [1],
                    ]
                ),
                new(
                    GeometryKind.Line,
                    [
                        [2],
                        [3],
                    ]
                ),
                new(
                    GeometryKind.Polygon,
                    [
                        [4, 4],
                        [5],
                    ]
                ),
            ],
            [new(GeometryKind.Empty, [])],
            [
                new(
                    GeometryKind.Polygon,
                    [
                        [4, 5],
                    ]
                ),
            ],
            [
                new(
                    GeometryKind.Line,
                    [
                        [2],
                    ]
                ),
            ],
        ];
        var owners = new List<int>(); // the row of each vertex
        var rows = new Row[shapes.Length];
        for (var row = 0; row < rows.Length; row++)
        {
            var first = owners.Count;
            owners.AddRange(Enumerable.Repeat(row, shapes[row].Sum(shape => shape.Parts.Sum(part => part.Sum()))));
            double[] xy = [.. Enumerable.Range(first, owners.Count - first).SelectMany(i => new double[] { i, 0 })];
            rows[row] = new Row((UInt128)row, 0, GeometryKind.Empty, xy) { Values = [$"k{row}"], Shapes = shapes[row] };
        }
        using var pages = new Pages();
        pages.Source["a"] = rows;
        pages.Source.ChunkRows = chunk;
        var request = Request(4, crs: FakeProjection.Degrees);

        for (var vertex = 0; vertex < owners.Count; vertex++)
        {
            pages.World.Projection.HasNoPlace = (x, _) => x == vertex;
            if (owners[vertex] == 4)
            {
                Assert.Equal("head 4 True\nk0\nk1\nk2\nk3\nend True\n", await pages.TextAsync(request));
                continue;
            }
            var error = await pages.ErrorAsync<UnwritableFeatureException>(request);
            Assert.Equal([$"k{owners[vertex]}"], error.Key);
            Assert.True(error.HasNoPlace);
        }
    }

    [Fact]
    public async Task The_key_of_the_row_comes_in_all_its_parts_and_with_its_gaps()
    {
        using var pages = new Pages();
        pages.Source["a"] = [Point(1) with { Values = ["3.5", null, "Çankaya", "not the key"], IsSurface = true }];

        var request = Request(5, layer: Layer("a", "b", "c")) with { Columns = ["d"] };
        var error = await pages.ErrorAsync<UnwritableFeatureException>(request);

        Assert.Equal(["3.5", null, "Çankaya"], error.Key);
    }

    /// <summary>So the same data gives the same error. Chunks go before, then decoder, projection and writer.</summary>
    [Fact]
    public async Task In_one_chunk_the_decoder_speaks_before_the_projection_and_both_before_the_writer()
    {
        using var pages = new Pages();
        pages.Source["a"] = [Point(1), Point(2), Point(3) with { IsSurface = true }, Point(4)];
        pages.World.Projection.HasNoPlace = (x, _) => x == 1;
        var writer = new PageWriter { OnBatch = _ => throw _error };

        Assert.Equal(("3", false), await EndAsync(count: 4, chunk: 1_024));
        Assert.Equal(("1", true), await EndAsync(count: 4, chunk: 2));
        Assert.Equal(("1", true), await EndAsync(count: 2, chunk: 1_024)); // the surface is the extra row
        Assert.Empty(writer.Calls);

        async Task<(string?, bool)> EndAsync(int count, int chunk)
        {
            pages.Source.ChunkRows = chunk;
            var request = Request(count, crs: FakeProjection.Degrees);
            var error = await pages.ErrorAsync<UnwritableFeatureException>(request, writer);
            return (Assert.Single(error.Key), error.HasNoPlace);
        }
    }

    // ---- errors of others

    [Theory]
    [MemberData(nameof(Places))]
    public async Task An_error_of_somebody_else_comes_out_as_it_is(Place place)
    {
        foreach (var expected in new Exception[] { _error, new FormatException("a mistake in the code") })
        {
            using var pages = new Pages();
            pages.Source["a"] = Points(5);
            pages.Source.ChunkRows = 2;
            var (decoded, transformed) = (0, 0);
            pages.Source.BeforeChunk = (chunk, _) =>
            {
                Fail(Place.Source, chunk == 2);
                return ValueTask.CompletedTask;
            };
            pages.Source.BeforeDecode = () => Fail(Place.Decoder, ++decoded == 2);
            pages.World.Projection.OnTransform = _ => Fail(Place.Projection, ++transformed == 2);
            var writer = new PageWriter
            {
                OnBatch = _ => Fail(Place.Batch, true),
                OnEnd = _ => Fail(Place.End, true),
                OnHead = _ => Fail(Place.Head, true),
            };

            Assert.Same(expected, await pages.ErrorAsync<Exception>(Request(5, crs: FakeProjection.Degrees), writer));

            void Fail(Place here, bool now)
            {
                if (here == place && now)
                {
                    throw expected;
                }
            }
        }
    }

    /// <summary>A page without its last rows would look complete.</summary>
    [Theory]
    [InlineData("another layer")]
    [InlineData("starts with 1")]
    [InlineData("leaves one out")]
    [InlineData("the same twice")]
    [InlineData("no last chunk")]
    [InlineData("no chunk")]
    [InlineData("too many rows")]
    [InlineData("too many chunks")]
    public async Task A_source_that_breaks_its_word_gives_no_page(string how)
    {
        using var pages = new Pages();
        var source = pages.Source;
        source["a"] = Points(6);
        source.ChunkRows = how switch
        {
            "no chunk" or "too many rows" => 1_024,
            "too many chunks" => 5, // the second one has only the row after the extra row
            _ => 2,
        };
        source.IgnoresPage = how.StartsWith("too many", StringComparison.Ordinal);
        source.LosesLastChunk = how is "no last chunk" or "no chunk";
        source.Forge = how switch
        {
            "another layer" => chunk => (1, chunk.Sequence),
            "starts with 1" => chunk => (0, chunk.Sequence + 1),
            "leaves one out" => chunk => (0, 2 * chunk.Sequence),
            "the same twice" => chunk => (0, chunk.Sequence / 2),
            _ => source.Forge,
        };

        Assert.IsType<InvalidOperationException>(await pages.ErrorAsync<Exception>(Request(4)));
    }
}
