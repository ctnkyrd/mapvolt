using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A column that nobody named and that the user may not read is left out, and the operator is told. A column that the
/// document names refuses the layer (<see cref="ColumnRightsTests"/>).
/// </summary>
public sealed class UnreadableColumnTests : IAsyncLifetime
{
    private const string Advice =
        "Grant SELECT on it only if it may be public, or list the wanted columns in `properties`.";

    public ValueTask InitializeAsync() => RightsSchema.CreateAsync();

    public ValueTask DisposeAsync() => RightsSchema.DropAsync();

    private static string Warning(string column) =>
        $"Layer harbour: the server may not read column \"{column}\", so WFS does not publish it. {Advice}";

    /// <summary>A second geometry is never published, so it needs no warning. Neither does the place of a row.</summary>
    private static async Task<LayerFacts> InspectAsync(
        string granted,
        string[]? properties,
        LayerServices services = LayerServices.Wms | LayerServices.Wfs
    )
    {
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(
            $"""
            {RightsSchema.Berths}
            ALTER TABLE berths ADD "Ölçü, 2" int, ADD centre geometry(Point, 3857);
            GRANT SELECT ({granted}) ON berths TO {RightsSchema.Reader};
            """
        );
        await using var sources = RightsSchema.Sources();
        var layer = RightsSchema.Layer() with
        {
            Geometry = "geom",
            Properties = properties?.ToImmutableArray(),
            Services = services,
        };
        return await sources.Get("city").InspectAsync(layer, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Without_a_list_the_columns_that_may_not_be_read_are_left_out_with_a_warning()
    {
        var facts = await InspectAsync("berth_no, label, depth, geom", properties: null);

        Assert.Equal(["berth_no", "label", "depth"], facts.Columns.Select(c => c.Name));
        Assert.Equal([Warning("remark"), Warning("Ölçü, 2")], facts.Warnings);
    }

    [Fact]
    public async Task Without_a_list_all_columns_come_when_all_may_be_read()
    {
        var facts = await InspectAsync("berth_no, label, depth, remark, \"Ölçü, 2\", geom, centre", properties: null);

        Assert.Equal(["berth_no", "label", "depth", "remark", "Ölçü, 2"], facts.Columns.Select(c => c.Name));
        Assert.Empty(facts.Warnings);
    }

    /// <summary>The operator has chosen already, or WFS does not offer the layer. Then the warning has nothing to say.</summary>
    [Theory]
    [InlineData("label", LayerServices.Wms | LayerServices.Wfs)]
    [InlineData(null, LayerServices.Wms)]
    public async Task With_a_list_or_without_WFS_they_are_left_out_in_silence(string? property, LayerServices services)
    {
        var facts = await InspectAsync("berth_no, label, depth, geom", property is null ? null : [property], services);

        Assert.Equal(["berth_no", "label", "depth"], facts.Columns.Select(c => c.Name));
        Assert.Empty(facts.Warnings);
    }
}
