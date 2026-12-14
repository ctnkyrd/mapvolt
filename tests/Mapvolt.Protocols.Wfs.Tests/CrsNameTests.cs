namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>The URN of a system (OGC 09-048r5). The Capabilities have the same names; their own tests compare them.</summary>
public sealed class CrsNameTests
{
    [Theory]
    [InlineData("EPSG:4326", "urn:ogc:def:crs:EPSG::4326")]
    [InlineData("EPSG:3857", "urn:ogc:def:crs:EPSG::3857")]
    [InlineData("EPSG:5254", "urn:ogc:def:crs:EPSG::5254")]
    [InlineData("CRS:84", "urn:ogc:def:crs:OGC:1.3:CRS84")]
    public void A_system_has_its_URN(string id, string expected) => Assert.Equal(expected, CrsNames.Urn(id));

    [Theory]
    [InlineData("")]
    [InlineData("EPSG:")]
    [InlineData("EPSG:abc")]
    [InlineData("ESRI:102100")]
    public void A_system_without_a_URN_is_our_mistake(string id) =>
        Assert.Throws<InvalidOperationException>(() => CrsNames.Urn(id));
}
