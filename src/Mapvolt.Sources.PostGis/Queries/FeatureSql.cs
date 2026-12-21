using System.Collections.Immutable;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tables;
using NpgsqlTypes;

namespace Mapvolt.Sources.PostGis.Queries;

/// <summary>The statements for a page of features and for their number. Every value comes as text.</summary>
internal static class FeatureSql
{
    /// <summary>The geometry, the mark of a surface, the columns of the key, then the columns to write.</summary>
    public static MapQuery Page(LayerQuery query, TableInfo table)
    {
        var key = query.Layer.Facts.Key;
        var columns = query.Columns;
        if (query.Page is not { AfterKey: null, Count: >= 0, StartIndex: >= 0 } page)
        {
            throw new NotSupportedException(
                "A page of features needs a size and a start, and cannot follow a key yet."
            );
        }

        if (
            key.IsDefaultOrEmpty
            || columns.IsDefault
            || columns.Length < key.Length
            || !columns.AsSpan(0, key.Length).SequenceEqual(key.AsSpan())
        )
        {
            throw new ArgumentException("The columns of a page begin with the key of the layer.", nameof(query));
        }

        var sql = new SqlText();
        sql.Add("SELECT ").Add(MapQuery.PostGis(table.GeometryColumn)).Add(".ST_AsBinary(");
        MapQuery.AppendGeometry(sql, table.GeometryColumn, tolerance: 0, query.Layer.Facts.Crs);
        sql.Add("),\n       ");
        // Where the geometry of a row with a shape can be NULL, the row says so itself: see AppendGeometry.
        sql.Add(
            table.GeometryColumn.Geometry!.IsSimple
                ? "0"
                : $"CASE WHEN {SqlName.Quote(table.GeometryColumn.Name)} IS NULL THEN 0 ELSE 1 END"
        );
        for (var i = 0; i < columns.Length; i++)
        {
            var column = Find(query, table, columns[i]);
            sql.Add(",\n       ").Add(i < key.Length ? KeyText(column) : Text(column));
        }

        sql.Add("\n").Add(table.From(key));
        MapQuery.AppendConditions(sql, query, table);
        sql.Add("\n").Add(table.OrderBy(key));
        sql.Add("\nLIMIT ").Value((long)page.Count, NpgsqlDbType.Bigint);
        sql.Add(" OFFSET ").Value(page.StartIndex, NpgsqlDbType.Bigint);
        return Build(sql, columns.Length, hasGeometry: true);
    }

    /// <summary>One row with the number of features. The conditions are those of the pages.</summary>
    public static MapQuery Count(LayerQuery query, TableInfo table)
    {
        var sql = new SqlText();
        sql.Add("SELECT pg_catalog.count(*)::pg_catalog.text\n").Add(table.From(query.Layer.Facts.Key));
        MapQuery.AppendConditions(sql, query, table);
        return Build(sql, columns: 1, hasGeometry: false);
    }

    private static MapQuery Build(SqlText sql, int columns, bool hasGeometry) =>
        new(sql.ToString(), sql.Values, GeometryEncoding.Wkb, SortKey.None, KeyIsUnique: false)
        {
            TextColumns = columns,
            HasGeometry = hasGeometry,
        };

    /// <summary>The form of section 10 of the specification. A date that XML cannot write counts as NULL.</summary>
    private static string Text(ColumnInfo column)
    {
        var name = SqlName.Quote(column.Name);
        // The untyped texts take the type of the column, through an operator of pg_catalog.
        var from = $"CASE WHEN pg_catalog.isfinite({name}) AND {name} OPERATOR(pg_catalog.>=)";
        return column.Attribute switch
        {
            AttributeType.Date => $"{from} '0001-01-01' THEN {name}::pg_catalog.text END",
            AttributeType.LocalDateTime =>
                $"{from} '0001-01-01' THEN pg_catalog.replace({name}::pg_catalog.text, ' ', 'T') END",
            AttributeType.Instant =>
                $"{from} '0001-01-01 00:00:00+00' THEN pg_catalog.replace({KeyText(column)}, ' ', 'T') OPERATOR(pg_catalog.||) 'Z' END",
            // PostgreSQL breaks the line after 76 characters.
            AttributeType.Bytes => $"pg_catalog.translate(pg_catalog.encode({name}, 'base64'), E'\\n', '')",
            _ => MapQuery.AsText(column),
        };
    }

    /// <summary>A text from which PostgreSQL reads the same value again, whatever the time zone of the user is.</summary>
    private static string KeyText(ColumnInfo column)
    {
        var name = SqlName.Quote(column.Name);
        return column.Attribute == AttributeType.Instant
            ? $"({name} AT TIME ZONE 'UTC')::pg_catalog.text"
            : MapQuery.AsText(column);
    }

    private static ColumnInfo Find(LayerQuery query, TableInfo table, string name) =>
        table.Find(name)
        ?? throw new MapvoltException(
            ErrorKind.SourceUnavailable,
            $"Layer {query.Layer.Definition.Name}: the table has changed since the configuration was loaded. "
                + "Ask the operator to check it."
        );
}
