using System.Text;
using System.Text.RegularExpressions;
using static Mapvolt.Protocols.Wfs.Tests.Filters;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Test 20: any text gives a tree of known parts or an error of ours with the locator filter.</summary>
public sealed class FilterFuzzTests
{
    private const int Seed = 20261215;
    private const int Rounds = 20_000;

    /// <summary>Values for the text of an element or an attribute: no markup, so the XML stays well formed.</summary>
    private static readonly string[] _values =
    [
        "",
        " ",
        "\t\n",
        "0",
        "-1",
        "2.5",
        "-0",
        "1e400",
        "NaN",
        "Infinity",
        "99999999999999999999",
        "1 2",
        "1 2 3",
        "28.9 40.9",
        "29.1 40.9",
        "true",
        "false",
        "2020-01-01",
        "İ",
        "ı",
        "%",
        "_",
        "\\",
        "*",
        "!",
        "!*",
        "a!",
        "&amp;",
        "&#199;",
        "geom",
        "kind",
        "floors",
        "duration",
        "mapvolt:kind",
        "mapvolt:geom",
        "x:kind",
        "@gml:id",
        "EPSG:4326",
        "urn:ogc:def:crs:EPSG::4326",
        "CRS:84",
        "EPSG:5254",
    ];

    private static readonly string[] _pieces =
    [
        "<",
        ">",
        "/>",
        "</",
        "&",
        "&amp;",
        "&#0;",
        "&#xD800;",
        "&#1114112;",
        "<!--",
        "-->",
        "<![CDATA[",
        "]]>",
        "<!DOCTYPE Filter [<!ENTITY x \"y\">]>",
        "<?pi x?>",
        "\"",
        "'",
        "=",
        ":",
        $" xmlns=\"{Fes}\"",
        " xmlns:fes=\"http://www.opengis.net/ogc\"",
        " xmlns:gml=\"http://www.opengis.net/gml\"",
        " xmlns:fes=\"\"",
        "fes:",
        "gml:",
        "mapvolt:",
        "<fes:Not>",
        "</fes:Not>",
        "<fes:And>",
        "<fes:Or>",
        "<fes:Literal>",
        "<fes:ValueReference>",
        "<PropertyName>",
        "geom",
        "kind",
        "floors",
        "duration",
        "İlçe_x0020_Sınırı",
        "_x0000_",
        "\u0000",
        "￾",
        "\uD800",
        "1e400",
        "NaN",
        "-0",
        "99999999999999999999",
        " ",
        "\n",
        "%",
        "_",
        "\\",
        "*",
        "!",
        " srsName=\"EPSG:4326\"",
        " srsName=\"urn:ogc:def:crs:EPSG::3857\"",
        " srsName=\"EPSG:5254\"",
        " matchCase=\"false\"",
        " wildCard=\"\"",
        " escapeChar=\"*\"",
    ];

    /// <summary>
    /// Most changes replace a value and keep the XML well formed, so that the terms are fuzzed and not only the reader
    /// of XML. Each recording is read on its own layer most of the time. The counts at the end show that the rounds
    /// reached trees and each kind of error: they fail if a change to the mutations stops at the XML again.
    /// </summary>
    [Fact]
    public async Task Random_and_mutated_filters_give_a_tree_or_an_error_of_ours()
    {
        var recorded = Directory
            .GetFiles(Path.Combine(AppContext.BaseDirectory, "filters"), "*.xml")
            .Where(file => new FileInfo(file).Length < 10_000)
            .Select(file =>
                (Xml: Page.Text(File.ReadAllBytes(file)), Layer: file.Contains("places") ? "places" : "parcels")
            )
            .ToArray();
        var random = new Random(Seed);
        var (trees, codes) = (0, new Dictionary<string, int>());

        await Task.Run(
                () =>
                {
                    for (var i = 0; i < Rounds; i++)
                    {
                        var (xml, layer) = recorded[random.Next(recorded.Length)];
                        xml = i % 10 == 0 ? Noise(random) : Mutate(random, xml);
                        layer = random.Next(5) switch
                        {
                            0 => "samples",
                            1 => layer == "places" ? "parcels" : "places",
                            _ => layer,
                        };
                        var requested = random.Next(4) switch
                        {
                            0 => Urn4326,
                            1 => Urn3857,
                            _ => null,
                        };
                        try
                        {
                            Text(Read(xml, layer, requested));
                            trees++;
                        }
                        catch (WfsException error)
                        {
                            Assert.True(
                                (error.Locator, error.Status) == ("filter", 400) && error.Message.Length > 0,
                                $"{error.Code} at {error.Locator} for: {xml}"
                            );
                            Assert.DoesNotContain(error.Message, c => char.IsControl(c));
                            codes[error.Code] = codes.GetValueOrDefault(error.Code) + 1;
                        }
                        catch (Exception other)
                        {
                            Assert.Fail($"{other.GetType().Name} for: {xml}\n{other}");
                        }
                    }
                },
                TestContext.Current.CancellationToken
            )
            .WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);

        var counts = $"{trees} trees, {string.Join(", ", codes.Select(code => $"{code.Value} {code.Key}"))}";
        Assert.True(trees > Rounds / 10, counts);
        string[] all = [Parsing, Invalid, NotSupported];
        Assert.All(all, code => Assert.True(codes.GetValueOrDefault(code) > Rounds / 100, counts));
    }

    private static string Noise(Random random)
    {
        var text = new StringBuilder();
        for (var i = random.Next(200); i > 0; i--)
        {
            text.Append(random.Next(4) == 0 ? _pieces[random.Next(_pieces.Length)] : (char)random.Next(0x10000));
        }
        return text.ToString();
    }

    private static string Mutate(Random random, string xml)
    {
        for (var i = random.Next(1, 3); i > 0; i--)
        {
            xml = random.Next(10) switch
            {
                < 4 => Replace(random, xml, ">([^<]*[^<\\s][^<]*)<"),
                < 8 => Replace(random, xml, "\\s(?!xmlns)[\\w:]+=\"([^\"]*)\""),
                _ => Break(random, xml),
            };
        }
        return xml;
    }

    /// <summary>A random value in place of one value of the filter: the text of a name, literal or corner, or an attribute.</summary>
    private static string Replace(Random random, string xml, string pattern)
    {
        var all = Regex.Matches(xml, pattern);
        if (all.Count == 0)
        {
            return xml;
        }
        var value = all[random.Next(all.Count)].Groups[1];
        return string.Concat(
            xml.AsSpan(0, value.Index),
            _values[random.Next(_values.Length)],
            xml.AsSpan(value.Index + value.Length)
        );
    }

    private static string Break(Random random, string xml)
    {
        var text = new StringBuilder(xml);
        var at = random.Next(text.Length + 1);
        var length = Math.Min(random.Next(1, 8), text.Length - at);
        switch (random.Next(10))
        {
            case < 3:
                text.Remove(at, length);
                break;
            case < 6:
                text.Insert(at, _pieces[random.Next(_pieces.Length)]);
                break;
            case < 8:
                text.Insert(at, text.ToString(at, length));
                break;
            case 8 when at < text.Length:
                text[at] = (char)random.Next(0x10000);
                break;
            default:
                text.Length = at;
                break;
        }
        return text.ToString();
    }
}
