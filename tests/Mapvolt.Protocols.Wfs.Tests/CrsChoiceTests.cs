using System.Collections.Immutable;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;
using static Mapvolt.Protocols.Wfs.Tests.SchemaRules;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>The systems of a type, and the names of section 5 of the specification that choose one.</summary>
public sealed class CrsChoiceTests
{
    private const string Urn = "urn:ogc:def:crs:EPSG::";
    private const string Http = "http://www.opengis.net/def/crs/EPSG/0/";

    private static FeatureType TypeOf(string layer) => FeatureTypes.Find(Full(), layer)!;

    [Theory]
    [InlineData("parcels", new[] { "EPSG:5254", "EPSG:4326", "EPSG:3857", "CRS:84" })]
    [InlineData("ponds", new[] { "EPSG:4326", "EPSG:3857", "CRS:84" })]
    [InlineData("lakes", new[] { "EPSG:3857", "EPSG:4326", "CRS:84" })]
    public void The_table_comes_first_and_each_system_once(string layer, string[] expected) =>
        Assert.Equal(expected, CrsNames.Offered(TypeOf(layer)));

    [Fact]
    public async Task The_capabilities_name_what_is_offered_in_its_order()
    {
        await using var server = TestServer.Start();
        foreach (var snapshot in new[] { Full(), Full().Without(["parcels", "lakes"]) })
        {
            var root = await server.GetCapabilitiesAsync(snapshot);

            Assert.All(FeatureTypes.Visible(snapshot), type =>
                Assert.Equal(
                    CrsNames.Offered(type).Select(CrsNames.Urn),
                    root.Descendants(WfsNs + "FeatureType")
                        .Single(element => element.Element(WfsNs + "Name")!.Value == FeatureTypes.QualifiedName(type))
                        .Elements()
                        .Where(element => element.Name.LocalName is "DefaultCRS" or "OtherCRS")
                        .Select(element => element.Value)
                )
            );
        }
    }

    /// <summary>Only the URN and the form of opengis.net/def follow EPSG. The answer repeats the name as it was sent.</summary>
    [Theory]
    [InlineData(Urn + "5254", "EPSG:5254", true)]
    [InlineData(Http + "5254", "EPSG:5254", true)]
    [InlineData("EPSG:5254", "EPSG:5254", false)]
    [InlineData("http://www.opengis.net/gml/srs/epsg.xml#5254", "EPSG:5254", false)]
    [InlineData(Urn + "4326", "EPSG:4326", true)]
    [InlineData(Http + "4326", "EPSG:4326", true)]
    [InlineData("EPSG:4326", "EPSG:4326", false)]
    [InlineData("http://www.opengis.net/gml/srs/epsg.xml#4326", "EPSG:4326", false)]
    [InlineData(Urn + "3857", "EPSG:3857", false)]
    [InlineData("EPSG:3857", "EPSG:3857", false)]
    [InlineData("urn:ogc:def:crs:OGC:1.3:CRS84", "CRS:84", false)]
    [InlineData("http://www.opengis.net/def/crs/OGC/1.3/CRS84", "CRS:84", false)]
    [InlineData("OGC:CRS84", "CRS:84", false)]
    [InlineData("CRS:84", "CRS:84", false)]
    public void Each_form_of_a_name_is_found(string name, string id, bool northFirst) =>
        Assert.Equal(
            new AnswerCrs(new Projection().Resolve(id), name, northFirst),
            CrsNames.Find(TypeOf("parcels"), name, new Projection())
        );

    /// <summary>The projection throws for every other system, so none of these may reach it.</summary>
    [Theory]
    [InlineData("ponds", "EPSG:5254")] // the system of another table
    [InlineData("ponds", Urn + "5254")]
    [InlineData("parcels", "EPSG:2320")]
    [InlineData("parcels", Urn + "2320")]
    [InlineData("parcels", "epsg:4326")]
    [InlineData("parcels", "URN:OGC:DEF:CRS:EPSG::4326")]
    [InlineData("parcels", "EPSG:04326")]
    [InlineData("parcels", "EPSG: 4326")]
    [InlineData("parcels", " EPSG:4326")]
    [InlineData("parcels", "EPSG:4326 ")]
    [InlineData("parcels", "EPSG:+4326")]
    [InlineData("parcels", "EPSG:4326.0")]
    [InlineData("parcels", "EPSG:٤٣٢٦")]
    [InlineData("parcels", "EPSG:99999999999999999999")]
    [InlineData("parcels", "urn:ogc:def:crs:EPSG:9.8:4326")] // section 5 has the form without a version only
    [InlineData("parcels", Http + "04326")]
    [InlineData("parcels", "https://www.opengis.net/def/crs/EPSG/0/4326")]
    [InlineData("parcels", "urn:ogc:def:crs:OGC::CRS84")]
    [InlineData("parcels", "CRS84")]
    [InlineData("parcels", "crs:84")]
    [InlineData("parcels", "EPSG:84")]
    [InlineData("parcels", "EPSG:")]
    [InlineData("parcels", "")]
    public void Every_other_name_is_not_offered(string layer, string name) =>
        Assert.Null(CrsNames.Find(TypeOf(layer), name, new Projection()));

    [Theory]
    [InlineData("parcels", "5254", true)]
    [InlineData("ponds", "4326", true)]
    [InlineData("lakes", "3857", false)]
    public void The_default_is_the_table_as_URN(string layer, string code, bool northFirst)
    {
        var type = TypeOf(layer);

        Assert.Equal(new AnswerCrs(type.Layer!.Facts.Crs, Urn + code, northFirst), CrsNames.Default(type));
        Assert.Equal(CrsNames.Default(type), CrsNames.Find(type, Urn + code, new Projection()));
    }

    /// <summary>The systems of the sample. Nothing else is needed to choose one.</summary>
    private sealed class Projection : IProjection
    {
        public Crs Resolve(string id) =>
            id switch
            {
                "EPSG:4326" => Wgs84,
                "EPSG:3857" => Mercator,
                "EPSG:5254" => Tm30,
                "CRS:84" => GeometryPages.Crs84,
                _ => throw new InvalidOperationException($"Asked for {id}."),
            };

        public Crs Connect(Crs table, Box? extent, ImmutableArray<Crs> others) => throw new NotSupportedException();

        public PixelBatch ToPixels(ICpuSlot s, GeometryBatch b, Crs f, MapView v, float t, IMemoryLease m) =>
            throw new NotSupportedException();

        public int Transform(ICpuSlot slot, Crs from, Crs to, Span<double> xy) => throw new NotSupportedException();

        public Box? TransformBounds(ICpuSlot slot, Crs from, Crs to, Box box) => throw new NotSupportedException();
    }
}
