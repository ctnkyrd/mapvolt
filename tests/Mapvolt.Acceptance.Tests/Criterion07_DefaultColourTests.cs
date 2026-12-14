using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>
/// Section 2.1, "A layer without styles": its colour comes from a list of 12 by its name. If an earlier layer of the
/// document without styles has that colour, the next free one is taken, so fewer than 13 such layers never look alike.
/// The specification names neither the list nor the hash, so the tests compare colours and expect none by value.
/// </summary>
[Trait("Criterion", "7")]
public sealed class Criterion07_DefaultColourTests(TestDatabase database)
{
    private const string Styled = "styled";

    /// <summary>These two names had the same colour once.</summary>
    [Theory]
    [InlineData("landuse", "buildings")]
    [InlineData("buildings", "landuse")]
    public async Task Two_layers_differ_and_the_first_keeps_its_own_colour(string first, string second)
    {
        var alone = await ColoursAsync(first);
        var both = await ColoursAsync(first, second);

        Assert.NotEqual(both[0], both[1]);
        Assert.Equal(alone[0], both[0]);
    }

    /// <summary>A layer with styles uses no colour of the list, so it moves no other layer.</summary>
    [Fact]
    public async Task A_layer_with_styles_takes_no_colour_away()
    {
        var without = await ColoursAsync("landuse", "buildings");
        var with = await ColoursAsync(Styled, "landuse", "buildings");

        Assert.Equal(without, with[1..]);
    }

    /// <summary>
    /// With 12 layers the whole list is in use. That 12 names have 12 different colours by chance happens about once in
    /// 18,600 times. The thirteenth layer repeats one of them.
    /// </summary>
    [Fact]
    public async Task Twelve_layers_have_twelve_colours_and_the_thirteenth_repeats_one()
    {
        string[] names =
        [
            "landuse",
            "buildings",
            "water",
            "parks",
            "districts",
            "parcels",
            "forests",
            "lakes",
            "zones",
            "blocks",
            "harbours",
            "fields",
            "schools",
        ];

        var colours = await ColoursAsync(names);

        Assert.Equal(12, colours[..12].Distinct().Count());
        Assert.Contains(colours[12], colours[..12]);
    }

    /// <summary>The fill inside of a square of 40 x 40 pixels, for each layer of a document in this order.</summary>
    private async Task<Pixel[]> ColoursAsync(params string[] names)
    {
        _ = database.ConnectionString;
        await using var server = await TestServer.StartAsync(
            Documents.WithLayers(
                string.Join(
                    '\n',
                    names.Select(name =>
                        $"  {name}: {{ source: city, table: mapvolt_acceptance.compass"
                        + (name == Styled ? ", styles: { default: { rules: [ { fill: \"#d02010\" } ] } } }" : " }")
                    )
                )
            )
        );
        var colours = new Pixel[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            var map = await server.GetMapAsync(MapQuery.Of(names[i]));
            colours[i] = map[60, 36];
            Assert.NotEqual(Pixel.Of("#ffffff"), colours[i]);
        }
        return colours;
    }
}
