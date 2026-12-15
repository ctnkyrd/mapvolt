using System.Text;
using static Mapvolt.Protocols.Wfs.Tests.Filters;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Test 20: any text gives a tree of known parts or an error of ours with the locator filter.</summary>
public sealed class FilterFuzzTests
{
    private const int Seed = 20261215;
    private const int Rounds = 20_000;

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

    [Fact]
    public async Task Random_and_mutated_filters_give_a_tree_or_an_error_of_ours()
    {
        var recorded = Directory
            .GetFiles(Path.Combine(AppContext.BaseDirectory, "filters"), "*.xml")
            .Where(file => new FileInfo(file).Length < 10_000)
            .Select(file => Page.Text(File.ReadAllBytes(file)))
            .ToArray();
        var random = new Random(Seed);
        var (trees, errors) = (0, 0);

        await Task.Run(
                () =>
                {
                    for (var i = 0; i < Rounds; i++)
                    {
                        var xml = i % 10 == 0 ? Noise(random) : Mutate(random, recorded[random.Next(recorded.Length)]);
                        var layer = random.Next(3) switch
                        {
                            0 => "parcels",
                            1 => "places",
                            _ => "samples",
                        };
                        var requested = random.Next(3) switch
                        {
                            0 => null,
                            1 => Urn4326,
                            _ => Urn3857,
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
                            errors++;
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

        Assert.True(trees > Rounds / 50 && errors > Rounds / 2, $"{trees} trees and {errors} errors");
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
        var text = new StringBuilder(xml);
        for (var i = random.Next(1, 3); i > 0; i--)
        {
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
        }
        return text.ToString();
    }
}
