using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tables;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The rule of section 10 of the specification, under Types, without a database, so that it holds also where no
/// PostGIS is installed from its scripts. The kind is PostgreSQL's <c>typtype</c>: b base, e enum, c composite, r range,
/// m multirange. Only a superuser can make a base type with a name of his choice; an array is a base type too, but its
/// name begins with an underscore.
/// </summary>
public sealed class TypeClassTests
{
    /// <summary>The names of pg_catalog and the published type of each, from the table of section 10.</summary>
    public static TheoryData<string, AttributeType> BuiltIn =>
        new()
        {
            { "int2", AttributeType.Int32 },
            { "int4", AttributeType.Int32 },
            { "int8", AttributeType.Int64 },
            { "float4", AttributeType.Double },
            { "float8", AttributeType.Double },
            { "numeric", AttributeType.Decimal },
            { "bool", AttributeType.Boolean },
            { "text", AttributeType.Text },
            { "varchar", AttributeType.Text },
            { "bpchar", AttributeType.Text },
            { "name", AttributeType.Text },
            { "uuid", AttributeType.Text },
            { "date", AttributeType.Date },
            { "time", AttributeType.Time },
            { "timestamp", AttributeType.LocalDateTime },
            { "timestamptz", AttributeType.Instant },
            { "interval", AttributeType.Duration },
            { "bytea", AttributeType.Bytes },
            { "json", AttributeType.Json },
            { "jsonb", AttributeType.Json },
        };

    [Theory]
    [MemberData(nameof(BuiltIn))]
    public void A_built_in_name_counts_in_pg_catalog(string type, AttributeType published)
    {
        var (columnClass, attribute) = Catalog.Classify(type, 'b', true);

        Assert.Equal(published, attribute);
        Assert.NotEqual((ColumnClass.Other, AttributeType.Text), (columnClass, attribute)); // what any unknown type gives
        Assert.NotEqual(ColumnClass.TextByCast, columnClass);
    }

    public static TheoryData<string> BuiltInNames => [.. BuiltIn.Select(row => (string)row.Data.Item1)];

    [Theory]
    [MemberData(nameof(BuiltInNames))]
    public void A_built_in_name_outside_pg_catalog_counts_by_its_kind(string type)
    {
        Assert.Equal((ColumnClass.Other, AttributeType.Text), Catalog.Classify(type, 'b', false));
        Assert.Equal((ColumnClass.TextByCast, AttributeType.Text), Catalog.Classify(type, 'e', false));
        Assert.Equal((ColumnClass.Other, AttributeType.Text), Catalog.Classify(type, 'c', false));
        Assert.Equal((ColumnClass.Other, AttributeType.Text), Catalog.Classify(type, 'r', false));
        Assert.Equal((ColumnClass.Other, AttributeType.Text), Catalog.Classify(type, 'm', false));
    }

    /// <summary>The class goes by its name, because the type ColumnClass is not public.</summary>
    [Theory]
    [InlineData("geometry", 'b', false, "Geometry", AttributeType.Bytes)]
    [InlineData("geometry", 'e', false, "TextByCast", AttributeType.Text)]
    [InlineData("geometry", 'm', false, "Other", AttributeType.Text)]
    [InlineData("geometry", 'c', false, "Other", AttributeType.Text)]
    [InlineData("geography", 'b', false, "Geography", AttributeType.Bytes)]
    [InlineData("geography", 'c', false, "Other", AttributeType.Text)]
    [InlineData("geography", 'e', false, "TextByCast", AttributeType.Text)]
    [InlineData("citext", 'b', false, "TextByCast", AttributeType.Text)]
    [InlineData("citext", 'm', false, "Other", AttributeType.Text)]
    [InlineData("citext", 'e', false, "TextByCast", AttributeType.Text)]
    [InlineData("int4", 'b', false, "Other", AttributeType.Text)]
    [InlineData("int4", 'r', false, "Other", AttributeType.Text)]
    [InlineData("int4", 'b', true, "Integer", AttributeType.Int32)]
    [InlineData("_json", 'b', false, "Other", AttributeType.Text)]
    [InlineData("_int4", 'b', true, "Other", AttributeType.Text)]
    [InlineData("level", 'e', false, "TextByCast", AttributeType.Text)]
    public void A_type_counts_by_name_schema_and_kind(
        string type,
        char kind,
        bool inCatalog,
        string columnClass,
        AttributeType attribute
    ) => Assert.Equal((Enum.Parse<ColumnClass>(columnClass), attribute), Catalog.Classify(type, kind, inCatalog));
}
