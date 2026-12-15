using System.Text;
using System.Xml.Linq;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Any query gives the document or a report of ours, never an internal error.</summary>
public sealed class FuzzTests
{
    private const int Seed = 20261214;
    private const int Rounds = 4_000;

    private static readonly string[] _queries =
    [
        "SERVICE=WFS&REQUEST=GetCapabilities",
        "SERVICE=WFS&ACCEPTVERSIONS=2.0.0,1.1.0,1.0.0&REQUEST=GetCapabilities",
        "SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType&TYPENAMES=mapvolt:parcels&TYPENAME=mapvolt:parcels",
        "SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:parcels&STARTINDEX=0&COUNT=10",
    ];

    private static readonly string[] _pieces =
    [
        "&",
        "&&",
        "=",
        ",",
        "%",
        "%2C",
        "%00",
        "%01",
        "%0D%0A",
        "%ED%A0%80", // half a surrogate pair
        "%EF%BF%BE", // U+FFFE
        "%F0%9F%97%BA",
        "%C4%B0",
        "%zz",
        "%3C%26%22%27%3E",
        "]]%3E",
        "+",
        "?",
        "/",
        ";",
        "&SERVICE=WMS",
        "&service=WFS",
        "&REQUEST=",
        "&request=GetCapabilities",
        "&REQUEST=Transaction",
        "&VERSION=",
        "&VERSION=2.0.2",
        "&VERSION=1.1.0",
        "&ACCEPTVERSIONS=",
        "&ACCEPTVERSIONS=99999999999999999999.0.0",
        "&ACCEPTVERSIONS=,,2.0.0",
        "&TYPENAME=",
        ",roads",
        ",,",
        "&OUTPUTFORMAT=",
        "&OUTPUTFORMAT=application/gml+xml;version=3.2",
        "&RESOLVE=none",
        "&RESOLVE=all",
        "&cql_filter=1",
        "&MAXFEATURES=-1",
        "&QUERY=%3C",
        "&COUNT=0",
        "&STARTINDEX=9223372036854775807",
        "&RESULTTYPE=hits",
        "&OUTPUTFORMAT=json",
        "&SRSNAME=CRS:84",
        "&BBOX=1,2,3,4",
        "&PROPERTYNAME=(*)",
        "&FILTER=%3Cfes:Filter%20xmlns:fes=%22http://www.opengis.net/fes/2.0%22/%3E",
    ];

    [Fact]
    public async Task Random_and_mutated_queries_give_the_document_or_a_report()
    {
        var random = new Random(Seed);
        await using var server = TestServer.Start();
        var (documents, reports) = (0, 0);

        for (var i = 0; i < Rounds; i++)
        {
            var query = i % 10 == 0 ? Noise(random) : Mutate(random);
            // Uri would repair broken escapes. The server must see them.
            var address = new Uri(
                $"{server.Address}wfs?{query}",
                new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }
            );
            using var response = await server.Client.GetAsync(address, TestContext.Current.CancellationToken);
            if ((int)response.StatusCode == 200)
            {
                documents++;
                var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                if (response.Content.Headers.ContentType?.MediaType == "application/geo+json")
                {
                    using var page = System.Text.Json.JsonDocument.Parse(body);
                }
                else if (XDocument.Parse(body).Root!.Name is not { LocalName: "schema" or "FeatureCollection" })
                {
                    SchemaRules.Check(body);
                }
            }
            else
            {
                reports++;
                await TestServer.ReadErrorAsync(response, 400, query);
            }
        }

        // Both ways must really have been taken, or the test says nothing.
        Assert.InRange(documents, Rounds / 20, Rounds);
        Assert.InRange(reports, Rounds / 4, Rounds);
    }

    private static string Noise(Random random)
    {
        var text = new StringBuilder();
        for (var n = random.Next(40); n > 0; n--)
        {
            _ = random.Next(3) == 0 ? text.Append(Character(random)) : text.Append(Piece(random));
        }
        return text.ToString();
    }

    private static string Mutate(Random random)
    {
        var text = new StringBuilder(_queries[random.Next(_queries.Length)]);
        for (var n = random.Next(1, 4); n > 0 && text.Length > 0; n--)
        {
            var at = random.Next(text.Length);
            switch (random.Next(4))
            {
                case 0:
                    text.Remove(at, Math.Min(random.Next(1, 10), text.Length - at));
                    break;
                case 1:
                    text.Insert(at, Piece(random));
                    break;
                case 2:
                    text[at] = Character(random);
                    break;
                default:
                    text.Append(Piece(random));
                    break;
            }
        }
        return text.ToString();
    }

    /// <summary>What a request line can hold: no space, no control character, no # that ends the query.</summary>
    private static char Character(Random random) => random.Next('!', '~') is var c && c == '#' ? '$' : (char)c;

    private static string Piece(Random random) => _pieces[random.Next(_pieces.Length)];
}
