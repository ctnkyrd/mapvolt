using System.Xml;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// From a name of a client to a column. Inside the module, because no operation shows it over HTTP before GetFeature.
/// The design fixes the name: filters and PROPERTYNAME have this one way.
/// </summary>
public sealed class PropertyTests
{
    private static FeatureType TypeWith(string[] columns, string geometry = "geom", string[]? properties = null)
    {
        var text = columns.Select(name => new AttributeColumn(name, AttributeType.Text)).ToArray();
        return FeatureTypes
            .Visible(Snapshot(null, Layer("parcels").Table(text, properties: properties, geometry: geometry)))
            .Single();
    }

    /// <summary>First the name as in the schema, then as in the table. A prefix is cut once.</summary>
    [Theory]
    [InlineData("name", "name")]
    [InlineData("mapvolt:name", "name")]
    [InlineData("İlçe", "İlçe")]
    [InlineData("2nd", "2nd")]
    [InlineData("_x0032_nd", "2nd")]
    [InlineData("mapvolt:_x0032_nd", "2nd")]
    [InlineData("a b", "a b")]
    [InlineData("a_x0020_b", "a b")] // also the real name of another column, but the schema wins
    [InlineData("mapvolt:a_x0020_b", "a b")]
    [InlineData("a_x005F_x0020_b", "a_x0020_b")]
    [InlineData("c_x0020_d", "c_x0020_d")] // there is no column "c d"
    [InlineData("x", "x")]
    [InlineData("mapvolt:x", "x")]
    [InlineData("mapvolt_x003A_x", "mapvolt:x")]
    [InlineData("mapvolt:mapvolt_x003A_x", "mapvolt:x")]
    [InlineData("mapvolt:mapvolt:x", "mapvolt:x")]
    [InlineData("\U0001F600", "\U0001F600")]
    [InlineData("_x0001F600_", "\U0001F600")]
    public void A_column_is_found_by_its_names(string name, string column)
    {
        var type = TypeWith(["name", "İlçe", "2nd", "a_x0020_b", "a b", "c_x0020_d", "x", "mapvolt:x", "\U0001F600"]);

        Assert.Equal(new Property(column, AttributeType.Text), type.Find(name));
    }

    /// <summary>The prefix is cut first. Only if that finds nothing it belongs to the name.</summary>
    [Fact]
    public void A_column_that_begins_with_the_prefix_is_found_if_there_is_no_other()
    {
        var type = TypeWith(["mapvolt:x"]);

        Assert.Equal(new Property("mapvolt:x", AttributeType.Text), type.Find("mapvolt:x"));
        Assert.Null(type.Find("x"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("mapvolt:")]
    [InlineData("Name")]
    [InlineData("NAME")]
    [InlineData("name ")]
    [InlineData("Geom")]
    [InlineData("ilçe")]
    [InlineData("MAPVOLT:name")]
    [InlineData("other:name")]
    [InlineData(":name")]
    [InlineData("parcels/name")]
    [InlineData("@gml:id")]
    [InlineData("gml:name")]
    [InlineData("*")]
    [InlineData("_xFFFFFFFF_")]
    [InlineData("_xD83D_")]
    public void Everything_else_is_not_found_in_the_same_way(string name) =>
        Assert.Null(TypeWith(["name", "İlçe"]).Find(name));

    [Theory]
    [InlineData("geom", "geom")]
    [InlineData("geom", "mapvolt:geom")]
    [InlineData("the geom", "the geom")]
    [InlineData("the geom", "the_x0020_geom")]
    [InlineData("a b", "a_x0020_b")] // as above: the schema wins over the column that is called so
    public void The_geometry_has_no_type_of_a_value(string geometry, string name) =>
        Assert.Equal(new Property(geometry, null), TypeWith(["id", "a_x0020_b"], geometry).Find(name));

    [Fact]
    public void Each_column_keeps_its_type()
    {
        var type = FeatureTypes.Find(Snapshot(null, Layer("samples").Table(ValuePages.Types)), "samples")!;

        Assert.Equal(ValuePages.Types, type.Columns);
        Assert.All(ValuePages.Types, column =>
            Assert.Equal(new Property(column.Name, column.Type), type.Find(column.Name))
        );
    }

    /// <summary>A page and a filter read the columns from here, not from the schema.</summary>
    [Fact]
    public void Only_published_columns_are_there_and_the_geometry_always()
    {
        var type = TypeWith(["id", "name", "owner"], properties: ["name", "geom", "gone", "id", "name"]);

        Assert.Equal(["name", "id"], type.Columns.Select(column => column.Name));
        Assert.Equal("geom", type.Geometry);
        Assert.Equal(new Property("geom", null), type.Find("geom"));
        Assert.Equal(new Property("id", AttributeType.Text), type.Find("id"));
        Assert.Null(type.Find("owner"));
        Assert.Null(type.Find("gone"));
    }

    [Fact]
    public void A_layer_that_is_away_has_no_columns()
    {
        var table = Layer("parcels").Table([new("id", AttributeType.Int32)], properties: ["id"]);
        var type = FeatureTypes.Find(Snapshot(null, table).Without(["parcels"]), "parcels")!;

        Assert.Empty(type.Columns);
        Assert.Null(type.Geometry);
        Assert.Null(type.Find("id"));
        Assert.Null(type.Find("geom"));
    }

    /// <summary>What a client reads in the schema always leads back, also if another column is really called so.</summary>
    [Fact]
    public void Every_name_of_a_random_schema_leads_to_its_column()
    {
        var random = new Random(20261214);
        for (var i = 0; i < 2_000; i++)
        {
            var name = RandomText.Name(random);
            string[] all = [.. new[] { name, XmlNames.Escape(name), RandomText.Name(random) }.Distinct()];
            random.Shuffle(all);
            var type = TypeWith(all[1..], geometry: all[0]);

            Assert.All(all, column =>
            {
                var decoded = XmlConvert.DecodeName(column);
                Assert.Equal(column, type.Find(XmlNames.Escape(column))?.Name);
                Assert.Equal(column, type.Find($"mapvolt:{XmlNames.Escape(column)}")?.Name);
                Assert.Equal(all.Contains(decoded) ? decoded : column, type.Find($"mapvolt:{column}")?.Name);
            });
        }
    }
}
