using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>The tools of these tests, checked without the server. They pass before any product code exists.</summary>
public sealed class ToolTests
{
    /// <summary>
    /// 3 x 5 pixels; row n uses the filter n, so all five occur. Written by a short Python script with zlib and read
    /// back by Pillow. Channels: R = 40 x + 7 y, G = 250 - 30 y, B = 33 x y mod 256, A = 255 - 50 x.
    /// </summary>
    private const string AllFilters =
        "iVBORw0KGgoAAAANSUhEUgAAAAMAAAAFCAYAAACAcVaiAAAAQUlEQVR42mNg+MXwX+MXw9mAXwyzGdnvADkMiudAmIn9EQMD+yNFIHZi"
        + "YOZzZGiQ+Oj0XOJj8HMWsAwDUIbBiQEA3EQTpIfzDAkAAAAASUVORK5CYII=";

    /// <summary>5 x 1 pixels, 2 bits each, indexes 0 1 2 3 1 into a palette whose first two colours are not opaque.</summary>
    private const string Palette =
        "iVBORw0KGgoAAAANSUhEUgAAAAUAAAABAgMAAABrkIxgAAAADFBMVEUBAgMEBQYHCAkKCwzcYzesAAAAAnRSTlMAgJsrThgAAAALSURBVHja"
        + "Y5B2AAAAeQBcnNAw9QAAAABJRU5ErkJggg==";

    [Fact]
    public void The_decoder_reads_every_filter()
    {
        var picture = Png.Decode(Convert.FromBase64String(AllFilters));

        Assert.Equal((3, 5), (picture.Width, picture.Height));
        for (var y = 0; y < 5; y++)
        {
            for (var x = 0; x < 3; x++)
            {
                var expected = new Pixel(
                    (byte)(40 * x + 7 * y),
                    (byte)(250 - 30 * y),
                    (byte)(33 * x * y),
                    (byte)(255 - 50 * x)
                );
                Assert.Equal(expected, picture[x, y]);
            }
        }
    }

    [Fact]
    public void The_decoder_reads_a_palette_with_transparency()
    {
        var picture = Png.Decode(Convert.FromBase64String(Palette));

        Pixel[] expected =
        [
            new(1, 2, 3, 0),
            new(4, 5, 6, 128),
            new(7, 8, 9, 255),
            new(10, 11, 12, 255),
            new(4, 5, 6, 128),
        ];
        Assert.Equal(expected, Enumerable.Range(0, 5).Select(x => picture[x, 0]));
    }

    [Fact]
    public void The_decoder_refuses_a_damaged_file()
    {
        var file = Convert.FromBase64String(AllFilters);
        file[50] ^= 1;

        Assert.ThrowsAny<Exception>(() => Png.Decode(file));
    }

    /// <summary>One wrong pixel is enough, and the message says which one.</summary>
    [Fact]
    public void A_comparison_finds_a_single_wrong_pixel()
    {
        var picture = Png.Decode(Convert.FromBase64String(Palette));

        var error = Assert.ThrowsAny<Exception>(() =>
            new ExpectedPicture("#00000000", 5, 1)
                .Fill(1, 0, 2, 1, "#04050680")
                .Fill(2, 0, 3, 1, "#070809")
                .Fill(3, 0, 4, 1, "#0a0b0c")
                .AssertEqualTo(picture)
        );

        Assert.Contains("1 pixels differ, the first in column 4, row 0", error.Message, StringComparison.Ordinal);
    }

    /// <summary>The guard of <see cref="GuardedServer"/> stops a program above its limit, and says why.</summary>
    [Fact]
    public async Task The_guard_stops_a_program_that_holds_too_much_memory()
    {
        await using var server = await GuardedServer.StartAsync(
            null,
            requestLimit: TimeSpan.FromSeconds(10),
            memoryLimit: 5_000_000,
            waitUntilReady: false
        );

        await server.Ended.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAnyAsync<Exception>(() => server.GetAsync(MapQuery.Of("any")));

        Assert.Contains("the guard stopped the program", error.Message, StringComparison.Ordinal);
    }
}
