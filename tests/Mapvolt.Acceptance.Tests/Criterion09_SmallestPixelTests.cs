using System.Diagnostics;
using System.Net;
using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>
/// Section 13, "Resolution": a pixel stands for at least 0.01 mm in both directions, and the work for a map never
/// depends on the size of a coordinate. A dashed line of 456 units in a box of one floating point step once filled
/// 3 GB in 1.5 s and ended the server. So these tests run the program in a process of its own, with a limit on its
/// memory and on the time of each request.
/// </summary>
[Trait("Criterion", "9")]
public sealed class Criterion09_SmallestPixelTests(TestDatabase database)
{
    private const double SmallestPixel = 0.00001; // 0.01 mm in the units of EPSG:3857, metres

    /// <summary>A point of the horizontal line from 3599900 4800156 to 3600356 4800156 (crossing, row 2).</summary>
    private const double X = 3600128;
    private const double Y = 4800156;

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10); // the default of section 1.2

    private static readonly string Layers = """
          dashed: { source: city, table: mapvolt_acceptance.crossing, styles: { default: { rules: [
            { when: { id: 2 }, stroke: { color: "#d02010", width: 2, dash: [8, 8] } } ] } } }
          dashed_casing: { source: city, table: mapvolt_acceptance.crossing, styles: { default: { rules: [
            { when: { id: 2 }, stroke: { color: "#d02010", width: 4, dash: [1, 1], casing: { color: "#202020", width: 2 } } } ] } } }
          solid: { source: city, table: mapvolt_acceptance.crossing, styles: { default: { rules: [
            { when: { id: 2 }, stroke: { color: "#d02010", width: 2 } } ] } } }
          compass: { source: city, table: mapvolt_acceptance.compass, styles: { default: { rules: [ { fill: "#d02010" } ] } } }
        """;

    /// <summary>The box is refused in each direction alone and in both, and the server is still there afterwards.</summary>
    [Theory]
    [InlineData(4096, 1, true, false)]
    [InlineData(4096, 4096, true, false)]
    [InlineData(1, 4096, false, true)]
    [InlineData(4096, 4096, false, true)]
    [InlineData(4096, 1, true, true)]
    [InlineData(4096, 4096, true, true)]
    public async Task A_box_of_one_floating_point_step_is_refused(int width, int height, bool narrow, bool flat)
    {
        await using var server = await StartAsync();
        var east = narrow ? Math.BitIncrement(X) : X + 256;
        var north = flat ? Math.BitIncrement(Y) : Y + 128;
        var south = flat ? Y : Y - 128;

        foreach (var layer in new[] { "dashed", "dashed_casing" })
        {
            await AssertRefusedAsync(server, MapQuery.Of(layer).Box(X, south, east, north).Size(width, height));
        }

        await AssertStillWorksAsync(server);
    }

    /// <summary>1% below the limit. The limit itself is not tested: the steps of a double near 3,600,000 blur it.</summary>
    [Theory]
    [InlineData(0.99, 1.01)]
    [InlineData(1.01, 0.99)]
    public async Task A_pixel_just_below_the_limit_is_refused(double wide, double high)
    {
        await using var server = await StartAsync();

        await AssertRefusedAsync(server, Around(MapQuery.Of("dashed"), 4096, 4096, wide, high));

        await AssertStillWorksAsync(server);
    }

    /// <summary>
    /// 1% above the limit. The line is 45 million pixels long here, the picture 4,096. The line runs exactly between
    /// the two middle rows and covers both. Dashes of 8 on and 8 off cover half of a row; where they start is left
    /// free, because a position of 22 million pixels leaves no digits for it in a float.
    /// </summary>
    [Theory]
    [InlineData("dashed", 4096, 0.45, 0.55)]
    [InlineData("dashed", 2, 0.45, 0.55)]
    [InlineData("solid", 4096, 1, 1)]
    public async Task A_pixel_just_above_the_limit_gives_the_right_picture_in_time(
        string layer,
        int height,
        double least,
        double most
    )
    {
        await using var server = await StartAsync();
        var watch = Stopwatch.StartNew();

        using var answer = await server.GetAsync(Around(MapQuery.Of(layer), 4096, height, 1.01, 1.01));
        var map = Png.Decode(await Wms.ReadMapAsync(answer));

        Assert.True(watch.Elapsed < Deadline, $"The map took {watch.Elapsed}.");
        Assert.Equal((4096, height), (map.Width, map.Height));
        for (var row = height / 2 - 1; row <= height / 2; row++)
        {
            Assert.InRange(ShareOfRed(map, row), least, most);
        }
        if (height > 2)
        {
            Assert.Equal(0, ShareOfRed(map, height / 2 - 3));
            Assert.Equal(0, ShareOfRed(map, height / 2 + 2));
        }
        await AssertStillWorksAsync(server);
    }

    private async Task<GuardedServer> StartAsync()
    {
        _ = database.ConnectionString;
        // Twice the deadline: an answer after the deadline is an error of its own, seen by the tests above.
        return await GuardedServer.StartAsync(
            Documents.WithLayers(Layers, "limits: { picture_side: 4096 }"),
            requestLimit: 2 * Deadline
        );
    }

    /// <summary>A box round the point on the line, with pixels of the given size in units of the limit.</summary>
    private static MapQuery Around(MapQuery query, int width, int height, double wide, double high)
    {
        var (x, y) = (width * wide * SmallestPixel / 2, height * high * SmallestPixel / 2);
        return query.Box(X - x, Y - y, X + x, Y + y).Size(width, height);
    }

    private static async Task AssertRefusedAsync(GuardedServer server, MapQuery query)
    {
        using var answer = await server.GetAsync(query);
        var error = await Wms.ReadErrorAsync(answer);

        Assert.Equal(HttpStatusCode.OK, error.Status);
        Assert.Equal("InvalidParameterValue", error.Code);
        Assert.Contains("BBOX", error.Text, StringComparison.Ordinal);
        Assert.Contains("0.01 mm", error.Text, StringComparison.Ordinal); // every limit appears in its text
    }

    private static async Task AssertStillWorksAsync(GuardedServer server)
    {
        using var answer = await server.GetAsync(MapQuery.Of("compass"));
        var map = Png.Decode(await Wms.ReadMapAsync(answer));

        Assert.Equal(Pixel.Of("#d02010"), map[60, 36]);
    }

    /// <summary>The covered part of a row: G goes from 255 without the line to 32 under it.</summary>
    private static double ShareOfRed(Png map, int row) =>
        Enumerable.Range(0, map.Width).Sum(column => (255 - map[column, row].G) / (255.0 - 32)) / map.Width;
}
