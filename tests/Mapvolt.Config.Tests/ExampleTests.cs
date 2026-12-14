using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

public sealed class ExampleTests
{
    private static ConfigurationDocument Parse(string text)
    {
        var result = ConfigurationDocument.Parse(text);
        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors));
        return result.Document;
    }

    [Fact]
    public void The_example_of_section_1_1_parses_to_the_expected_values()
    {
        var document = Parse(Example.Text);

        var server = document.Server;
        Assert.Equal("City maps", server.Title);
        Assert.Equal(new Uri("https://maps.example.org/gis"), server.PublicUrl);
        Assert.Equal([System.Net.IPNetwork.Parse("10.0.0.0/8")], server.TrustedProxies);
        Assert.Equal(["https://app.example.org"], server.Cors);
        Assert.Equal(["EPSG:5254", "EPSG:2320"], server.Crs);
        Assert.Equal("https://maps.example.org/gis/features", server.FeatureNamespace);
        Assert.Equal(TimeSpan.FromSeconds(10), server.Limits.Deadline);
        Assert.Equal(2_000_000, server.Limits.LiveRows);
        Assert.Equal(128L * 1024 * 1024, server.Limits.WaitingBytes);
        Assert.Equal(10_000, server.Limits.PageFeatures);
        Assert.Null(server.Limits.PictureSide);

        var source = Assert.Single(document.Sources);
        Assert.Equal(new SourceDefinition("city", "env:CITY_DB", GeometryEncoding.Twkb, 1.1), source);

        Assert.Equal(["parcels", "roads", "stops"], document.Layers.Select(l => l.Name));
        var parcels = document.Layers[0];
        Assert.Equal("Parcels", parcels.Title);
        Assert.Equal("", parcels.Abstract);
        Assert.Equal("city", parcels.Source);
        Assert.Equal("cadastre.parcels", parcels.Table);
        Assert.Equal(LayerServices.Wms | LayerServices.Wfs, parcels.Services);
        Assert.Equal(OverviewMode.Auto, parcels.Overview);
        Assert.True(parcels.Key.IsEmpty);
        Assert.Null(parcels.Properties);

        var roads = document.Layers[1];
        Assert.Equal("roads", roads.Title);
        Assert.Equal(new Compare("tunnel", CompareOperator.Equal, false), roads.Filter);

        var stops = document.Layers[2];
        Assert.Equal(["stop_code"], stops.Key);
        Assert.Equal(["stop_code", "name", "opened_at"], stops.Properties!.Value);
    }

    [Fact]
    public async Task The_example_compiles_with_conditions_and_rules_as_written()
    {
        var document = Parse(Example.Text);

        var result = await SnapshotCompiler.CompileAsync(
            document,
            7,
            new FakeSources(FakeSource.ForExample()),
            new FakeProjection(),
            TestContext.Current.CancellationToken
        );

        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors));
        var snapshot = result.Snapshot;
        Assert.Equal(7, snapshot.Revision);
        Assert.Equal(document.Digest, snapshot.Digest);

        var parcels = snapshot.Layers["parcels"];
        Assert.Equal([new Compare("status", CompareOperator.Equal, "disputed")], parcels.Conditions);
        Assert.Equal(["default", "outline"], parcels.Styles.Select(s => s.Name));
        Assert.Equal(0.8f, parcels.Styles[0].Opacity);
        Assert.Equal(1f, parcels.Styles[1].Opacity);
        Assert.Equal([0, -1], parcels.Styles[0].Rules.Select(r => r.Condition));
        Assert.Equal(new Rgba(0xd0, 0x50, 0x40, 255), parcels.Styles[0].Rules[0].Fill);
        Assert.Equal(1.5f, parcels.Styles[0].Rules[0].Line!.Width);

        var roads = snapshot.Layers["roads"];
        Assert.Equal(3, roads.Conditions.Length);
        Assert.Equal([0, 1, 2, -1], roads.Styles[0].Rules.Select(r => r.Condition));
        var any = Assert.IsType<AnyOf>(roads.Conditions[1]);
        Assert.Equal(new object[] { "primary", "secondary" }, any.Values.ToArray());
        var footway = roads.Styles[0].Rules[2];
        Assert.Equal(0, footway.FromScale);
        Assert.Equal(10000, footway.ToScale);
        Assert.Equal([4f, 3f], footway.Line!.Dash);
        var casing = roads.Styles[0].Rules[0].Line!;
        Assert.Equal(new Rgba(0x80, 0x40, 0x10, 255), casing.CasingColor);
        Assert.Equal(1f, casing.CasingWidth);
        Assert.True(double.IsPositiveInfinity(roads.Styles[0].Rules[0].ToScale));

        var symbol = snapshot.Layers["stops"].Styles[0].Rules[0].Symbol!;
        Assert.Equal(SymbolShape.Circle, symbol.Shape);
        Assert.Equal(8f, symbol.Size);
        Assert.Equal(new Rgba(0x20, 0x60, 0xc0, 255), symbol.Fill);
        Assert.Equal(new Rgba(255, 255, 255, 255), symbol.Outline!.Color);
    }
}
