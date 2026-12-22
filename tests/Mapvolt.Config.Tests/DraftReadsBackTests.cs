using static Mapvolt.Config.Tests.DraftReader;

namespace Mapvolt.Config.Tests;

/// <summary>
/// The last check of a draft, before anybody sees it: the document must say what was meant and nothing more. Each
/// changed text here is a valid document, so it is the comparison that refuses it and not the reader.
/// </summary>
[Trait("Package", "Draft")]
public sealed class DraftReadsBackTests
{
    private static readonly DraftLayer B = Layer("a", "b");
    private static readonly DraftLayer C = Layer("a", "c");
    private static readonly string Good = Write(B, C)!;

    private static bool ReadsBack(string text) => Draft.ReadsBack(text, Connection, [B, C], ["a_b", "a_c"]);

    /// <summary>The part is replaced where it stands first and where it stands last, so each layer has its turn.</summary>
    private static void IsRefused(string part, string changed)
    {
        Assert.True(ReadsBack(Good));
        foreach (var at in new[] { Good.IndexOf(part), Good.LastIndexOf(part) })
        {
            Assert.True(at >= 0, $"The draft has no {part}:\n{Good}");
            var text = Good.Remove(at, part.Length).Insert(at, changed);

            var result = ConfigurationDocument.Parse(text);
            Assert.True(result.IsValid, $"{string.Join("\n", result.Errors)}\n{text}");
            Assert.False(ReadsBack(text), $"This reads back as if nothing was changed:\n{text}");
        }
    }

    [Theory]
    [InlineData("abstract: x")]
    [InlineData("srid: 3857")]
    [InlineData("key: id")]
    [InlineData("filter: { a: 1 }")]
    [InlineData("extent: [0, 0, 1, 1]")]
    [InlineData("services: [wms]")]
    [InlineData("properties: [a]")]
    [InlineData("properties: []")]
    [InlineData("refresh: 6h")]
    [InlineData("overview: off")]
    public void One_more_line_in_a_layer_is_refused(string line) =>
        IsRefused("    geometry: geom\n", $"    geometry: geom\n    {line}\n");

    [Theory]
    [InlineData("  a_b:\n", "  a_x:\n")]
    [InlineData("title: b\n", "title: x\n")]
    [InlineData("title: c\n", "title: x\n")]
    [InlineData("table: \"a.c\"", "table: \"a.x\"")]
    [InlineData("geometry: geom", "geometry: other")]
    [InlineData("- stroke:", "- when: { a: 1 }\n            stroke:")]
    [InlineData("- stroke:", "- scale: { from: 100 }\n            stroke:")]
    [InlineData("- stroke:", "- scale: { to: 100 }\n            stroke:")]
    [InlineData("- stroke:", "- fill: \"#ffffff\"\n          - stroke:")] // a second rule
    [InlineData("      default:\n", "      default:\n        opacity: 0.5\n")]
    [InlineData("      default:\n", "      more: { rules: [{ fill: \"#ffffff\" }] }\n      default:\n")]
    [InlineData("version: 1\n", "version: 1\nserver: { title: x }\n")]
    [InlineData("sources:\n", "sources:\n  more: { type: postgis, connection: env:MORE }\n")]
    [InlineData("env:CITY_DB", "env:OTHER")]
    [InlineData("type: postgis", "type: postgis, transfer: wkb")]
    [InlineData("type: postgis", "type: postgis, random_page_cost: 4")]
    public void A_changed_line_is_refused(string part, string changed) => IsRefused(part, changed);

    [Fact]
    public void Other_layers_than_the_meant_ones_are_refused()
    {
        Assert.True(ReadsBack(Good));
        Assert.False(Draft.ReadsBack(Good, Connection, [B], ["a_b"]));
        Assert.False(Draft.ReadsBack(Good, Connection, [], []));
        Assert.False(Draft.ReadsBack(Good, Connection, [B, C, Layer("a", "d")], ["a_b", "a_c", "a_d"]));
        Assert.False(Draft.ReadsBack(Good, Connection, [C, B], ["a_c", "a_b"]));
        Assert.False(Draft.ReadsBack(Good, Connection, [B, C], ["a_c", "a_b"]));
    }

    /// <summary>With layers, clients need rights in each of them. Without layers, only the clients differ.</summary>
    [Fact]
    public void Clients_and_a_text_that_is_no_document_are_refused()
    {
        var empty = Write()!;
        var clients = empty.Replace("version: 1\n", "version: 1\nclients: { x: {} }\n");

        Assert.True(Draft.ReadsBack(empty, Connection, [], []));
        Assert.True(ConfigurationDocument.Parse(clients).IsValid);
        Assert.False(Draft.ReadsBack(clients, Connection, [], []));
        Assert.False(Draft.ReadsBack("", Connection, [], []));
    }
}
