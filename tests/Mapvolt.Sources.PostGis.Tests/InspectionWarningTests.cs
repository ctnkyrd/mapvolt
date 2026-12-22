using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tables;
using Mapvolt.Testing;
using static Mapvolt.Sources.PostGis.InspectionWarning;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>The kind of a warning, by which the host orders and counts its lines.</summary>
public sealed class InspectionWarningTests
{
    /// <summary>
    /// Each table has one fault, so a real inspection gives one warning. Without WFS a layer needs no key, and nothing
    /// is said about it. Schema writers and closed columns need other roles: their texts are tested below.
    /// </summary>
    [Theory]
    [InlineData(NoSpatialIndex, "id int PRIMARY KEY", "1", false)]
    [InlineData(KeyNotUnique, "id int", "1", true, true, "id")]
    [InlineData(KeyWithoutOrder, "id json", "'1'", true, true, "id")]
    [InlineData(NoKey, "id int", "1")]
    [InlineData(null, "id int", "1", true, true, null, false)]
    [InlineData(Surface, "id int PRIMARY KEY", "1", true, true, null, true, "TIN(((0 0, 1 1, 1 0, 0 0)))")]
    [InlineData(NoExtent, "id int PRIMARY KEY", null)]
    [InlineData(NoStatistics, "id int PRIMARY KEY", "1", true, false)]
    public async Task A_real_warning_has_its_kind(
        InspectionWarning? kind,
        string id,
        string? row,
        bool indexed = true,
        bool analysed = true,
        string? key = null,
        bool wfs = true,
        string shape = "POINT(1 2)"
    )
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS reader_tests.faulty;
            CREATE TABLE reader_tests.faulty ({id}, geom geometry({shape.Split('(')[0]}, 3857))
                WITH (autovacuum_enabled = false);
            {(indexed ? "CREATE INDEX ON reader_tests.faulty USING gist (geom);" : "")}
            {(row is null ? "" : $"INSERT INTO reader_tests.faulty VALUES ({row}, 'SRID=3857;{shape}');")}
            {(analysed ? "ANALYZE reader_tests.faulty;" : "")}
            """
        );
        var layer = Layers.Layer("reader_tests.faulty", key: key is null ? null : [key]) with
        {
            Services = wfs ? LayerServices.Wms | LayerServices.Wfs : LayerServices.Wms,
        };
        await using var sources = ReaderDatabase.Sources();

        var facts = await sources.Get("city").InspectAsync(layer, TestContext.Current.CancellationToken);

        InspectionWarning[] expected = kind is { } one ? [one] : [];
        Assert.Equal(expected, facts.Warnings.Select(InspectionWarnings.KindOf));
    }

    /// <summary>Whoever makes a table chooses its name, and it must not choose the kind of the warning.</summary>
    [Fact]
    public async Task The_name_of_a_table_does_not_change_the_kind_and_stands_quoted()
    {
        const string Name = "No key in x: No statistics for y: every role may \"create\"";
        const string Quoted = "\"reader_tests\".\"No key in x: No statistics for y: every role may \"\"create\"\"\"";
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"DROP TABLE IF EXISTS {Quoted}; CREATE TABLE {Quoted} (geom geometry(Point, 3857)) WITH (autovacuum_enabled = false)"
        );
        await using var sources = ReaderDatabase.Sources();
        var layer = Layers.Layer($"reader_tests.{Name}", extent: Layers.Everything);
        var facts = await sources.Get("city").InspectAsync(layer, TestContext.Current.CancellationToken);
        string[] texts =
        [
            $"No spatial index on {Quoted}: every map reads the whole table. Run CREATE INDEX ON {Quoted} USING gist (\"geom\").",
            $"No key in {Quoted}: WFS does not offer this layer. Name one with key, or create a primary key.",
            $"No statistics for {Quoted}: row counts are guesses. Run ANALYZE {Quoted}.",
        ];
        Assert.Equal(texts, facts.Warnings.OrderBy(InspectionWarnings.KindOf));
        Assert.Equal([NoSpatialIndex, NoKey, NoStatistics], texts.Select(InspectionWarnings.KindOf));
    }

    /// <summary>Whoever makes a column or a role chooses its name, and it must not choose the kind of the warning.</summary>
    [Theory]
    [InlineData("every role may create objects in schema public")]
    [InlineData("the server may not read column x, so WFS does not publish it.")]
    [InlineData("No spatial index on x: every map reads the whole table.")]
    public void The_name_of_a_column_or_a_role_does_not_change_the_kind(string name)
    {
        static InspectionWarning KindOf(string? text) => InspectionWarnings.KindOf(text!);
        const string Prefix = "Layer layer: ";

        Assert.Equal(Other, KindOf($"{Prefix}something new: {name}"));
        Assert.Equal(UnreadableColumn, KindOf($"{Prefix}the server may not read column \"{name}\", so WFS does not"));
        Assert.Equal(SchemaWriters, KindOf($"{Prefix}the role \"{name}\" may create objects in schema \"public\","));
        Assert.Equal(SchemaWriters, KindOf(Inspector.SchemaWritersWarning("layer", "public", false, [name, "b"])));
        Assert.Equal(SchemaWriters, KindOf(Inspector.SchemaWritersWarning("layer", name, true, null)));
    }
}
