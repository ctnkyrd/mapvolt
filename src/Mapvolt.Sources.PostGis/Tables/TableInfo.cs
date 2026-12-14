using System.Collections.Immutable;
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
);

/// <summary>The declared type of a geometry column. <c>Name</c> is upper case without Z and M.</summary>
internal sealed record GeometryType(string Name, int Srid, bool MayHaveZOrM)
{
    /// <summary>The types that TWKB and the decoders know. Such a column needs no test per row.</summary>
    public bool IsSimple =>
        Name is "POINT" or "LINESTRING" or "POLYGON" or "MULTIPOINT" or "MULTILINESTRING" or "MULTIPOLYGON";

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

    public ColumnInfo? Find(string column) => Columns.FirstOrDefault(c => c.Name == column);
}
