using static Mapvolt.Protocols.Wfs.Tests.Filters;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// The links of a page (wfs-5-7, "Head"). The pairs of the query stay as the client sent them, byte for byte and in
/// their order; only STARTINDEX, COUNT and key leave, and RESULTTYPE for the link of hits. The query comes as ASP.NET
/// gives it, with its question mark.
/// </summary>
public sealed class PageLinksTests
{
    private const string Address = "https://maps.example";
    private const string Wfs = Address + "/wfs?";
    private const string Get = "SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:parcels";

    private static GetFeature Request(int count, long start, bool isHits = false) =>
        new(FeatureTypes.Find(Document, "parcels")!, [], true, Urn3857, null, null, count, start, true, false, isHits);

    private static (string? Next, string? Previous) Of(string query, int count, long start, bool isHits = false) =>
        PageLinks.Of(Address, "?" + query, Request(count, start, isHits));

    /// <summary>The address in the stored page of wfs-5-7.</summary>
    [Fact]
    public void The_schema_is_described_for_the_layer() =>
        Assert.Equal(
            Wfs + "SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType&TYPENAMES=mapvolt:parcels",
            PageLinks.Schema(Address, FeatureTypes.Find(Document, "parcels")!)
        );

    [Fact]
    public void The_first_page_has_a_next_and_no_previous() =>
        Assert.Equal(($"{Wfs}{Get}&COUNT=2&STARTINDEX=2", null), Of($"{Get}&COUNT=2", count: 2, start: 0));

    [Fact]
    public void Pairs_keep_their_order_and_letter_case()
    {
        const string query =
            "typeNames=mapvolt:parcels&startindex=4&Request=GetFeature&count=2&service=WFS&RESULTTYPE=results&version=2.0.0";
        const string kept = "typeNames=mapvolt:parcels&Request=GetFeature&service=WFS&RESULTTYPE=results&version=2.0.0";

        Assert.Equal(
            ($"{Wfs}{kept}&COUNT=2&STARTINDEX=6", $"{Wfs}{kept}&COUNT=2&STARTINDEX=2"),
            Of(query, count: 2, start: 4)
        );
    }

    /// <summary>Not decoded and encoded again: %26 stays an ampersand inside FILTER, a plus sign stays a space.</summary>
    [Fact]
    public void Values_stay_byte_for_byte_and_unknown_parameters_stay()
    {
        const string filter = "FILTER=%3Ca%3E%26amp%3B%2B+b%C4%B0%3C%2Fa%3E";
        const string query =
            $"{Get}&{filter}&COUNTRY=tr&keys=1&STARTINDEX=0&COUNT=10&key=secret&KEY=x&startIndex=0&foo";

        Assert.Equal(
            ($"{Wfs}{Get}&{filter}&COUNTRY=tr&keys=1&foo&COUNT=10&STARTINDEX=10", null),
            Of(query, count: 10, start: 0)
        );
    }

    [Fact]
    public void Previous_never_starts_below_0()
    {
        Assert.Equal(
            ($"{Wfs}{Get}&COUNT=5&STARTINDEX=8", $"{Wfs}{Get}&COUNT=3&STARTINDEX=0"),
            Of($"{Get}&STARTINDEX=3&COUNT=5", count: 5, start: 3)
        );
        Assert.Equal(
            ($"{Wfs}{Get}&COUNT=5&STARTINDEX=10", $"{Wfs}{Get}&COUNT=5&STARTINDEX=0"),
            Of($"{Get}&STARTINDEX=5&COUNT=5", count: 5, start: 5)
        );
    }

    /// <summary>The next page would be the same request.</summary>
    [Fact]
    public void Count_0_has_no_links() => Assert.Equal((null, null), Of($"{Get}&STARTINDEX=5&COUNT=0", 0, 5));

    /// <summary>The first page of the hits, with the size of a page if COUNT was not sent (7.7.4.2).</summary>
    [Fact]
    public void Hits_lead_to_their_first_page()
    {
        Assert.Equal(
            ($"{Wfs}{Get}&COUNT=10000&STARTINDEX=0", null),
            Of($"{Get}&RESULTTYPE=hits&COUNT=", count: 10_000, start: 0, isHits: true)
        );
        Assert.Equal(
            ($"{Wfs}{Get}&COUNT=5&STARTINDEX=20", null),
            Of($"resultType=HITS&{Get}&STARTINDEX=20&COUNT=5", count: 5, start: 20, isHits: true)
        );
    }
}
