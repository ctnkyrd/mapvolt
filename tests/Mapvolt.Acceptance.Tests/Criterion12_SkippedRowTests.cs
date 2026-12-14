using System.Text.RegularExpressions;
using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>
/// A row that cannot be drawn does not end the map (section 4), but it does not vanish either: the log names the layer
/// and the number of rows. The program runs in a process of its own, so the log is the one an operator reads.
/// </summary>
[Trait("Criterion", "12")]
public sealed class Criterion12_SkippedRowTests(TestDatabase database)
{
    // "far" has one polygon with coordinates above 1e9, "surfaces" a triangle, a TIN and a polyhedral surface. Both
    // have one good row, the rectangle 40 40 80 80. The names of the layers hold no digit on purpose.
    private static readonly string Layers = """
          lost_one: { source: city, table: mapvolt_acceptance.geometry_cases, filter: { grp: far }, styles: { default: { rules: [ { fill: "#d02010" } ] } } }
          lost_three: { source: city, table: mapvolt_acceptance.geometry_cases, filter: { grp: surfaces }, styles: { default: { rules: [ { fill: "#d02010" } ] } } }
        """;

    [Theory]
    [InlineData("lost_one", 1)]
    [InlineData("lost_three", 3)]
    public async Task The_map_comes_and_the_log_names_the_layer_and_the_number_of_skipped_rows(string layer, int rows)
    {
        _ = database.ConnectionString;
        await using var server = await GuardedServer.StartAsync(
            Documents.WithLayers(Layers),
            requestLimit: TimeSpan.FromSeconds(20)
        );

        using var answer = await server.GetAsync(MapQuery.Of(layer));
        var map = Png.Decode(await Wms.ReadMapAsync(answer));

        new ExpectedPicture().Fill(40, 40, 80, 80, "#d02010").AssertEqualTo(map);
        // The number by itself, not as a part of a time, a date, an address or another number.
        var number = new Regex($@"(?<![\d:.\-T]){rows}(?![\d:\-]|\.\d)");
        await server.UntilLoggedAsync(
            line => line.Contains(layer, StringComparison.Ordinal) && number.IsMatch(line),
            TimeSpan.FromSeconds(5),
            $"No line of the log names {layer} and the number {rows}"
        );
    }
}
