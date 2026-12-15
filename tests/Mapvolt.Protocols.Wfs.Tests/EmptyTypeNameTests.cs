using static Mapvolt.Protocols.Wfs.Tests.GetFeatureReaderTests;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>An empty piece of TYPENAMES is a name that does not exist, never a second layer.</summary>
public sealed class EmptyTypeNameTests
{
    public static readonly TheoryData<string> Empty =
    [
        "mapvolt:parcels,",
        ",mapvolt:parcels",
        "mapvolt:parcels,,mapvolt:parcels",
        ",",
    ];

    [Theory]
    [MemberData(nameof(Empty))]
    public void GetFeature_refuses_an_empty_name_as_unknown(string names) =>
        AssertRefused(WfsException.InvalidParameterValue, "typenames", $"{Base}&TYPENAMES={names}");

    /// <summary>Two real layers stay a join, also with an empty piece beside them.</summary>
    [Fact]
    public void Two_layers_and_an_empty_piece_are_still_a_join() =>
        AssertRefused(WfsException.OptionNotSupported, "typenames", $"{Base}&TYPENAMES=parcels,,places");

    [Theory]
    [MemberData(nameof(Empty))]
    public async Task DescribeFeatureType_refuses_an_empty_name_as_unknown(string names)
    {
        await using var server = FeatureServer.Start();

        var error = await server.GetErrorAsync($"{TestServer.DescribeFeatureType}&TYPENAMES={names}");

        Assert.Equal(("InvalidParameterValue", "typenames"), (error.Code, error.Locator));
    }
}
