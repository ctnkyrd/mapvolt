namespace Mapvolt.Architecture.Tests;

/// <summary>The README says what the WFS does today, and claims no conformance (no CITE run for WFS yet).</summary>
public sealed class ReadmeTests
{
    private static readonly string Text = File.ReadAllText(Path.Combine(Repository.Root, "README.md"))
        .ReplaceLineEndings("\n");

    [Fact]
    public void The_readme_lists_wfs_among_what_works_with_an_example_for_qgis_and_for_ogr2ogr()
    {
        Assert.DoesNotContain("Not yet: WFS", Text, StringComparison.Ordinal);
        Assert.All(Text.Split('\n').Where(line => line.StartsWith("Not yet", StringComparison.Ordinal)), line =>
            Assert.DoesNotContain("WFS", line, StringComparison.Ordinal)
        );
        Assert.DoesNotContain("WFS come next", Text.ReplaceLineEndings(" "), StringComparison.Ordinal);
        Assert.Contains(
            "\n- WFS 2.0.0: GetCapabilities, DescribeFeatureType and GetFeature",
            Text,
            StringComparison.Ordinal
        );
        Assert.Contains("http://localhost:8080/wfs", Text, StringComparison.Ordinal);
        Assert.Contains(
            "ogr2ogr -f GPKG out.gpkg WFS:\"http://localhost:8080/wfs\" mapvolt:roads",
            Text,
            StringComparison.Ordinal
        );
    }

    [Theory]
    [InlineData("compliant")]
    [InlineData("conformant")]
    [InlineData("certified")]
    public void The_readme_claims_no_conformance(string word)
    {
        Assert.DoesNotContain(word, Text, StringComparison.OrdinalIgnoreCase);
    }
}
