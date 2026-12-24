using System.Diagnostics;
using Mapvolt.Core;
using static Mapvolt.Engine.Tests.World;

namespace Mapvolt.Engine.Tests;

public sealed class LimitTests
{
    private static readonly Rgba _red = new(200, 40, 40, 255);

    private static MapLayer Parcel(string name = "parcels") => Layer(name, Style(Rule(_red)));

    private static Row[] Points(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new Row((UInt128)i, 0, GeometryKind.Point, i % 100, i / 100 % 100))];

    private static async Task<MapvoltException> FailsAsync(World world, MapRequest request)
    {
        var error = await Assert.ThrowsAsync<MapvoltException>(() => world.BytesAsync(request));
        world.AssertIdle();
        return error;
    }

    [Fact]
    public async Task Too_many_rows_end_with_the_sentence_of_the_specification()
    {
        using var world = new World();
        world.Source["parcels"] = Points(2_000);
        world.Source["stops"] = Points(4_000);
        world.Limits = world.Limits with { LiveRows = 5_000 };
        var error = await FailsAsync(world, Request(100, 100, Parcel(), Parcel("stops")));

        Assert.Equal(ErrorKind.LimitReached, error.Kind);
        Assert.Equal(
            "This map contains more than 5,000 features, most of them in layer stops. Zoom in, or ask the operator for a scale range.",
            error.Message
        );

        world.Limits = world.Limits with { LiveRows = 6_000 };
        await world.BytesAsync(Request(100, 100, Parcel(), Parcel("stops")));
    }

    [Fact]
    public async Task Too_much_memory_ends_every_time_with_the_same_number()
    {
        using var world = new World();
        world.Source["stops"] = Points(3_000);
        world.Source["parcels"] = Parcels(60_000, extent: 100, size: 1);
        world.Limits = world.Limits with { WaitingBytes = 4L << 20 };
        var random = new Random(1);
        HashSet<string> texts = [];
        for (var i = 0; i < 12; i++)
        {
            var delay = i % 3;
            world.Source.BeforeChunk = async (_, ct) =>
            {
                if (delay > 0 && random.Next(4) == 0)
                {
                    await Task.Delay(delay, ct);
                }
            };
            world.Source.BeforeDecode = delay == 0 ? () => Thread.SpinWait(50_000) : null;
            var error = await FailsAsync(world, Request(100, 100, Parcel("stops"), Parcel()));
            Assert.Equal(ErrorKind.LimitReached, error.Kind);
            texts.Add(error.Message);
        }
        // 1 + 12 + 40 + 24 + 32 = 109 bytes per parcel, and 3 numbers per chunk: 4 MB are full in chunk 38.
        Assert.Equal(
            "Layer parcels: 38,912 features read, then the memory limit of one map (4 MB) was reached. Zoom in, or ask the operator for a scale range.",
            Assert.Single(texts)
        );
    }

    [Fact]
    public async Task Layers_that_fit_one_after_the_other_never_fail()
    {
        using var world = new World();
        string[] names = ["a", "b", "c", "d", "e"];
        foreach (var name in names)
        {
            world.Source[name] = Parcels(35_000, extent: 100, size: 1);
        }
        world.Limits = world.Limits with { WaitingBytes = 4L << 20 };
        world.Source.BeforeDecode = () => Thread.SpinWait(20_000); // the reader runs ahead
        for (var i = 0; i < 5; i++)
        {
            await world.BytesAsync(Request(100, 100, [.. names.Select(Parcel)]));
        }
        world.AssertIdle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_reader_leaves_room_for_the_decoder(bool sourceAsksForRoom)
    {
        // 15 MB for maps. The source offers 20 MB in chunks of 1 MB and is faster than the decoder; the rows that
        // wait need 10 MB. If the reader filled the share, decoding would fail although the map fits.
        using var world = new World(container: 64_000_000);
        var line = new double[128];
        world.Source["parcels"] =
        [
            .. Enumerable.Range(0, 20 * 1_024).Select(i => new Row((UInt128)i, 0, GeometryKind.Line, line)),
        ];
        world.Source.BeforeDecode = () => Thread.Sleep(5);
        world.Source.AsksForRoom = sourceAsksForRoom;

        await world.BytesAsync(Request(100, 100, Parcel()));
        world.AssertIdle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_reader_leaves_room_to_transform_long_lines(bool sourceAsksForRoom)
    {
        // As above, with one line of 65,536 vertices in a chunk, and a projection that needs 1 MB more for its ring.
        using var world = new World(container: 64_000_000);
        var line = new double[2 * 65_536];
        world.Source["parcels"] =
        [
            .. Enumerable.Range(0, 20).Select(i => new Row((UInt128)i, 0, GeometryKind.Line, line)),
        ];
        world.Source.ChunkRows = 1;
        world.Source.BeforeDecode = () => Thread.Sleep(5);
        world.Source.AsksForRoom = sourceAsksForRoom;
        world.Projection.TransformsRings = true;

        await world.BytesAsync(Request(100, 100, Parcel()));
        world.AssertIdle();
    }

    [Fact]
    public async Task A_share_used_by_others_is_busy_and_by_this_map_alone_a_limit()
    {
        // 64 MB container: 15 MB for maps, of which 4 MB and the pixels are taken at the start.
        using var world = new World(
            container: 64_000_000,
            rules: new MapRules { Patience = TimeSpan.FromMilliseconds(50) }
        );
        world.Source["parcels"] = Parcels(240_000, extent: 100, size: 1);

        var alone = await FailsAsync(world, Request(100, 100, Parcel()));
        Assert.Equal(ErrorKind.LimitReached, alone.Kind);
        Assert.Contains("the memory limit of one map (15.3 MB) was reached", alone.Message, StringComparison.Ordinal);

        using (world.Budget.TryOpen(MemoryShare.Maps, 4_000_000))
        {
            var error = await Assert.ThrowsAsync<MapvoltException>(() => world.BytesAsync(Request(100, 100, Parcel())));
            Assert.Equal(ErrorKind.Busy, error.Kind);
            Assert.Equal("The server is busy.", error.Message);
        }
        using (world.Budget.TryOpen(MemoryShare.Maps, 14_000_000))
        {
            var queries = world.Source.Queries.Count;
            var error = await Assert.ThrowsAsync<MapvoltException>(() => world.BytesAsync(Request(100, 100, Parcel())));
            Assert.Equal(ErrorKind.Busy, error.Kind);
            Assert.Equal(queries, world.Source.Queries.Count); // refused before it read
        }
        world.AssertIdle();
    }

    [Fact]
    public async Task A_picture_that_never_fits_names_the_largest_one()
    {
        using var world = new World(container: 200_000_000);
        var error = await FailsAsync(world, Request(4_096, 4_096));

        Assert.Equal(ErrorKind.LimitReached, error.Kind);
        Assert.Contains($"at most {world.Budget.PictureSide} x", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(100, ErrorKind.Busy, "The map was not finished within 0.2 seconds. Try again, or zoom in.")]
    [InlineData(
        101,
        ErrorKind.LimitReached,
        "101 features read, then the time limit of one map (0.2 seconds) was reached. Zoom in, or ask the operator for a scale range."
    )]
    public async Task The_deadline_asks_to_try_again_only_if_that_can_help(int rows, ErrorKind kind, string text)
    {
        using var world = new World(rules: new MapRules { HeavyRows = 100 });
        world.Limits = world.Limits with { Deadline = TimeSpan.FromMilliseconds(200) };
        world.Source["parcels"] = Points(rows + 1);
        world.Source.ChunkRows = rows;
        world.Source.BeforeChunk = async (chunk, ct) =>
        {
            if (chunk == 1)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
        };
        var started = Stopwatch.StartNew();
        var error = await FailsAsync(world, Request(100, 100, Parcel()));

        Assert.Equal(kind, error.Kind);
        Assert.Equal(text, error.Message);
        Assert.InRange(started.ElapsedMilliseconds, 190, 5_000);
    }

    [Fact]
    public async Task An_error_of_the_source_comes_out_as_it_is()
    {
        using var world = new World();
        world.Source["parcels"] = Points(5_000);
        var expected = new MapvoltException(ErrorKind.SourceUnavailable, "The database does not answer.");
        world.Source.BeforeChunk = (chunk, _) => chunk == 3 ? throw expected : ValueTask.CompletedTask;

        Assert.Same(expected, await FailsAsync(world, Request(100, 100, Parcel())));
    }

    [Theory]
    [InlineData(512, 129, 43, 3_456)]
    [InlineData(1_024, 258, 86, 4_096)]
    [InlineData(4_096, 1_031, 344, 4_096)]
    public void The_shares_are_those_of_the_specification(int container, int maps, int others, int side)
    {
        var budget = new MemoryBudget((long)container << 20);

        Assert.Equal(maps, Math.Round(budget.ShareSize(MemoryShare.Maps) / 1e6));
        Assert.Equal(others, Math.Round(budget.ShareSize(MemoryShare.Features) / 1e6));
        Assert.Equal(others, Math.Round(budget.ShareSize(MemoryShare.Builder) / 1e6));
        Assert.Equal(side, budget.PictureSide);
    }

    [Theory]
    [InlineData(128L << 20, "128 MB")]
    [InlineData(128_000_000, "128 MB")]
    [InlineData(1_500_000, "1.5 MB")]
    [InlineData(4_096, "4,096 bytes")]
    public void Sizes_read_as_they_were_written(long bytes, string text) => Assert.Equal(text, Texts.Size(bytes));
}
