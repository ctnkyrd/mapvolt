using System.Collections.Immutable;
using System.Globalization;
using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Tables;

internal enum TableKind
{
    Table,
    Partitioned,
    Foreign,
    View,
    MaterialisedView,
}

/// <summary>How values of a column are compared. The type of a parameter follows the column, never the document.</summary>
internal enum ColumnClass
{
    Integer,
    Real,
    Double,
    Decimal,
    Boolean,
    Text,

    /// <summary>Enumerations and the like: compared as text.</summary>
    TextByCast,
    Date,
    Time,
    Timestamp,
    TimestampWithZone,
    Uuid,
    Geometry,
    Geography,
    Other,
}

internal sealed record ColumnInfo(
    string Name,
    ColumnClass Class,
    AttributeType Attribute,
    string TypeName,
    bool NotNull,
    GeometryType? Geometry
)
{
    /// <summary>Texts that differ can be equal in its collation. PostgreSQL has no LIKE for them.</summary>
    public bool IsNondeterministic { get; init; }
}

/// <summary>The declared type of a geometry column. <c>Name</c> is upper case without Z and M.</summary>
internal sealed record GeometryType(string Name, int Srid, bool MayHaveZOrM)
{
    /// <summary>The types that TWKB and the decoders know. Such a column needs no test per row.</summary>
    public bool IsSimple =>
        Name is "POINT" or "LINESTRING" or "POLYGON" or "MULTIPOINT" or "MULTILINESTRING" or "MULTIPOLYGON";

    /// <summary>The column takes no multiple shape. A curve that is made straight stays a single one.</summary>
    public bool IsSingle =>
        Name is "POINT" or "LINESTRING" or "POLYGON" or "CIRCULARSTRING" or "COMPOUNDCURVE" or "CURVEPOLYGON";

    public GeometryKind? OnlyKind =>
        Name switch
        {
            "POINT" or "MULTIPOINT" => GeometryKind.Point,
            "LINESTRING" or "MULTILINESTRING" or "CIRCULARSTRING" or "COMPOUNDCURVE" or "MULTICURVE" =>
                GeometryKind.Line,
            "POLYGON" or "MULTIPOLYGON" or "CURVEPOLYGON" or "MULTISURFACE" => GeometryKind.Polygon,
            _ => null,
        };

    public bool IsSurface => Name is "TRIANGLE" or "TIN" or "POLYHEDRALSURFACE";
}

/// <summary>What the SQL needs to know about a table. Names are as the database spells them.</summary>
internal sealed record TableInfo(
    uint Oid,
    string Schema,
    string Name,
    TableKind Kind,
    bool HasChildren,
    double CountedRows,
    ImmutableArray<ColumnInfo> Columns,
    ColumnInfo GeometryColumn
)
{
    public string QuotedName => $"{SqlName.Quote(Schema)}.{SqlName.Quote(Name)}";

    /// <summary>The table of every statement that reads rows for a client, under the name of <see cref="Alias"/>.</summary>
    public string From(ImmutableArray<string> key) => $"FROM {QuotedName} AS {Alias(key)}";

    /// <summary>
    /// A name that is no column: t, or else t1, t2 and so on. In PostgreSQL a bare name that is no column can mean the
    /// table, and then it is the whole row. So a column that was dropped after the inspection must never have the name
    /// by which the statement calls the table: its filter would let every row through, and its place in a page would
    /// show all columns. Without an alias that name is the one of the table.
    /// </summary>
    public string Alias(ImmutableArray<string> key)
    {
        var alias = "t";
        for (var i = 1; Find(alias) is not null || (!key.IsDefault && key.Contains(alias)); i++)
        {
            alias = string.Create(CultureInfo.InvariantCulture, $"t{i}");
        }

        return alias;
    }

    /// <summary>
    /// The order of a page. With the alias: a bare name would mean the text that the page selects under that name, and
    /// as a text 10 comes before 2.
    /// </summary>
    public string OrderBy(ImmutableArray<string> key)
    {
        var alias = Alias(key);
        return "ORDER BY " + string.Join(", ", key.Select(name => $"{alias}.{SqlName.Quote(name)}"));
    }

    public ColumnInfo? Find(string column) => Columns.FirstOrDefault(c => c.Name == column);
}
