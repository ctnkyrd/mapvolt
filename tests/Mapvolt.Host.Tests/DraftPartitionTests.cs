using Mapvolt.Config;
using Mapvolt.Sources.PostGis;
using static Mapvolt.Host.Tests.DraftWordsRig;

namespace Mapvolt.Host.Tests;

/// <summary>The draft counts the partitions in one line of its header, whatever else it says there.</summary>
[Trait("Package", "Draft")]
public sealed class DraftPartitionTests
{
    private static string[] Header(int partitions, string? schema, params SurveyedTable[] tables)
    {
        const string Reference = "env:CITY_DB";
        var words = DraftWords.Of(new Survey([.. tables], 3, false) { Partitions = partitions }, schema, Reference);
        var text = Draft.Write(Reference, words.Header, words.Layers, words.LeftOut)!;
        return text[..text.IndexOf("\n\n", StringComparison.Ordinal)].Split('\n');
    }

    /// <summary>With layers, with left out tables only, and with no table that has a geometry.</summary>
    [Theory]
    [InlineData(null, 1, 1)]
    [InlineData("s", 1, 0)]
    [InlineData(null, 0, 1)]
    [InlineData("s", 0, 2)]
    [InlineData(null, 0, 0)]
    [InlineData("s", 0, 0)]
    public void Partitions_have_one_line_in_every_header(string? schema, int layers, int leftOut)
    {
        SurveyedTable[] tables =
        [
            .. Enumerable.Range(1, layers).Select(i => Layer("s", $"a{i}")),
            .. Enumerable.Range(1, leftOut).Select(i => LeftOut(TableProblemKind.NoSrid, "s", $"b{i}")),
        ];
        var without = Header(0, schema, tables);
        Assert.DoesNotContain(without, l => l.Contains("partition", StringComparison.OrdinalIgnoreCase));

        foreach (var (count, start) in new[] { (1, "1 partition "), (2, "2 partitions "), (1234, "1,234 partitions ") })
        {
            var with = Header(count, schema, tables);

            var line = Assert.Single(with.Except(without));
            Assert.StartsWith($"# {start}", line, StringComparison.Ordinal);
            Assert.Equal(without, with.Where(l => l != line)); // all other lines stay as they are
            Assert.InRange(Array.IndexOf(with, line), 1, with.Length - 2);
        }
    }

    /// <summary>The name of the schema can be right, so the partitions come before the advice to check it.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void A_schema_of_partitions_only_says_so_before_it_asks_to_check_the_name(int partitions)
    {
        string[] expected =
        [
            "# NOTHING IS PUBLISHED: this draft has no layers.",
            "# No table or view in schema \"s\" has a geometry or geography column.",
            .. partitions == 0
                ? Array.Empty<string>()
                : ["# 2 partitions are not listed, because each is part of a partitioned table."],
            "# Check the name of the schema.",
        ];

        Assert.Equal(expected, Header(partitions, "s"));
    }
}
