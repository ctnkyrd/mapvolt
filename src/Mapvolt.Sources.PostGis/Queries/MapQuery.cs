using System.Globalization;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tables;
using Npgsql;
using NpgsqlTypes;

namespace Mapvolt.Sources.PostGis.Queries;

/// <summary>What the third column holds and how it becomes a sort key (section 7 of the specification).</summary>
internal enum SortKey
{
    /// <summary>No column: the hash of the geometry bytes.</summary>
    Geometry,

    /// <summary>The value, in its order.</summary>
    Integer,

    /// <summary>The hash of the text form.</summary>
    Text,

    /// <summary>Place of the row in the table.</summary>
    Place,

    /// <summary>The same, with the partition in a fourth column.</summary>
    PlaceInPartition,
}

/// <summary>The statement for one layer of a map.</summary>
internal sealed record MapQuery(
    string Sql,
    IReadOnlyList<NpgsqlParameter> Values,
    GeometryEncoding Encoding,
    SortKey SortKey,
    bool KeyIsUnique
)
{
    /// <summary>PostGIS accepts -7 to 7 digits in TWKB.</summary>
    private const int MostDigits = 7;

    /// <summary>
    /// Null: no rule is active at this scale, so there is nothing to read.
    /// </summary>
    public static MapQuery? Build(LayerQuery query, TableInfo table, GeometryEncoding transfer)
    {
        if (query.Purpose != QueryPurpose.Map)
        {
            throw new NotSupportedException($"{query.Purpose} is built with a later work package.");
        }

        var rules = ActiveRules(query.Style, query.ScaleDenominator);
        if (rules.Count == 0)
        {
            return null;
        }

        var facts = query.Layer.Facts;
        var digits = transfer == GeometryEncoding.Twkb ? Digits(query.Tolerance, facts.Crs.AreaOfUse) : null;
        var sql = new SqlText();
        sql.Add("SELECT ");
        if (digits is { } number)
        {
            sql.Add("ST_AsTWKB(");
            AppendGeometry(sql, table.GeometryColumn, query.Tolerance, facts.Crs);
            sql.Add(", ").Value(number, NpgsqlDbType.Integer).Add(")");
        }
        else
        {
            sql.Add("ST_AsBinary(");
            AppendGeometry(sql, table.GeometryColumn, query.Tolerance, facts.Crs);
            sql.Add(")");
        }

        sql.Add(",\n       ");
        AppendRule(sql, rules, query.Layer, table);
        var key = AppendKey(sql, facts, table);
        sql.Add("\nFROM ").Add(table.QuotedName).Add("\nWHERE ");
        AppendConditions(sql, query, rules, table);
        return new MapQuery(
            sql.ToString(),
            sql.Values,
            digits is null ? GeometryEncoding.Wkb : GeometryEncoding.Twkb,
            key,
            facts.KeyIsUnique || key is SortKey.Place or SortKey.PlaceInPartition
        );
    }

    /// <summary>
    /// Decimals for which rounding moves a coordinate by at most the tolerance: half a unit of the last digit.
    /// Null: more digits than TWKB has, so the request reads WKB.
    /// </summary>
    public static int? Digits(double tolerance, Box area)
    {
        if (!(tolerance > 0))
        {
            return null;
        }

        for (var digits = -MostDigits; digits <= MostDigits; digits++)
        {
            if (LargestError(digits, area) <= tolerance)
            {
                return digits;
            }
        }

        return null;
    }

    /// <summary>
    /// Half a unit, and for negative digits a little more: PostGIS keeps the factor 0.1, 0.01 ... as a 32 bit
    /// number (<c>float factor[4]</c> in lwout_twkb.h), which is wrong by up to 6e-8 of the coordinate. That is
    /// up to 1 m at the edge of EPSG:3857.
    /// </summary>
    internal static double LargestError(int digits, Box area)
    {
        var half = 0.5 * Math.Pow(10, -digits);
        if (digits >= 0)
        {
            return half;
        }

        var farthest = Math.Max(
            Math.Max(Math.Abs(area.MinX), Math.Abs(area.MaxX)),
            Math.Max(Math.Abs(area.MinY), Math.Abs(area.MaxY))
        );
        return half + (farthest * Math.Abs(((float)Math.Pow(10, digits) * Math.Pow(10, -digits)) - 1));
    }

    public static bool HasActiveRule(LayerQuery query) => ActiveRules(query.Style, query.ScaleDenominator).Count > 0;

    /// <summary>The rules of this scale in order, up to the first one that is always true.</summary>
    private static List<(int Index, int Condition)> ActiveRules(CompiledStyle? style, double scale)
    {
        if (style is null)
        {
            return [(0, -1)];
        }

        var active = new List<(int, int)>();
        for (var i = 0; i < style.Rules.Length; i++)
        {
            var rule = style.Rules[i];
            if (scale < rule.FromScale || scale >= rule.ToScale)
            {
                continue;
            }

            active.Add((i, rule.Condition));
            if (rule.Condition < 0)
            {
                break;
            }
        }

        return active;
    }

    /// <summary>
    /// The column itself if its type allows nothing else. Otherwise curves are made straight, collections are
    /// sorted by kind, and surfaces give NULL: one of them would make ST_AsTWKB fail the whole query.
    /// </summary>
    private static void AppendGeometry(SqlText sql, ColumnInfo column, double tolerance, Crs crs)
    {
        var type = column.Geometry!;
        var name = SqlName.Quote(column.Name);
        // First of all: ST_CollectionExtract gives its empty results without Z, and ST_Collect refuses the mixture.
        var flat = type.MayHaveZOrM ? $"ST_Force2D({name})" : name;
        if (type.IsSimple)
        {
            sql.Add(flat);
        }
        else
        {
            // Largest distance between arc and line. Section 4: 1 mm or 1e-8 degrees where nothing else is asked for.
            var deviation =
                tolerance > 0 ? tolerance
                : crs.IsGeographic ? 1e-8
                : 1e-3;
            var straight = $"ST_CurveToLine({flat}, {sql.Parameter(deviation, NpgsqlDbType.Double)}, 1, 1)";
            sql.Add(
                $"""
                CASE WHEN ST_GeometryType({name}) IN ('ST_Point', 'ST_LineString', 'ST_Polygon', 'ST_MultiPoint', 'ST_MultiLineString', 'ST_MultiPolygon')
                                 THEN {flat}
                                 WHEN ST_GeometryType({name}) IN ('ST_CircularString', 'ST_CompoundCurve', 'ST_CurvePolygon', 'ST_MultiCurve', 'ST_MultiSurface')
                                 THEN {straight}
                                 WHEN ST_GeometryType({name}) = 'ST_GeometryCollection'
                                 THEN ST_Collect(ARRAY[
                                   ST_CollectionExtract({straight}, 1),
                                   ST_CollectionExtract({straight}, 2),
                                   ST_CollectionExtract({straight}, 3)]) END
                """
            );
        }
    }

    private static void AppendRule(
        SqlText sql,
        List<(int Index, int Condition)> rules,
        CompiledLayer layer,
        TableInfo table
    )
    {
        if (rules[0].Condition < 0)
        {
            sql.Add(rules[0].Index.ToString(CultureInfo.InvariantCulture));
            return;
        }

        sql.Add("CASE");
        foreach (var (index, condition) in rules)
        {
            if (condition >= 0)
            {
                sql.Add(" WHEN ");
                FilterSql.Append(sql, layer.Conditions[condition], table);
                sql.Add(" THEN ");
            }
            else
            {
                sql.Add(" ELSE ");
            }

            sql.Add(index.ToString(CultureInfo.InvariantCulture));
        }

        sql.Add(" END");
    }

    private static SortKey AppendKey(SqlText sql, LayerFacts facts, TableInfo table)
    {
        if (facts.Key.IsDefaultOrEmpty)
        {
            // A foreign table has no places, and a materialised view gets new ones with every refresh.
            if (table.Kind is not (TableKind.Table or TableKind.Partitioned))
            {
                return SortKey.Geometry;
            }

            var parts = table.HasChildren || table.Kind == TableKind.Partitioned;
            sql.Add(parts ? ",\n       ctid, tableoid" : ",\n       ctid");
            return parts ? SortKey.PlaceInPartition : SortKey.Place;
        }

        sql.Add(",\n       ");
        if (facts.Key is [var only] && table.Find(only) is { } column)
        {
            sql.Add(SqlName.Quote(only));
            if (column.Class == ColumnClass.Integer)
            {
                return SortKey.Integer;
            }

            if (column.Class != ColumnClass.Text)
            {
                sql.Add("::text");
            }

            return SortKey.Text;
        }

        sql.Add("ROW(").Add(string.Join(", ", facts.Key.Select(SqlName.Quote))).Add(")::text");
        return SortKey.Text;
    }

    private static void AppendConditions(
        SqlText sql,
        LayerQuery query,
        List<(int Index, int Condition)> rules,
        TableInfo table
    )
    {
        var geometry = SqlName.Quote(table.GeometryColumn.Name);
        if (query.Box is { } box)
        {
            // && compares boxes only and does not look at the SRID.
            sql.Add(geometry)
                .Add(" && ST_MakeEnvelope(")
                .Value(box.MinX, NpgsqlDbType.Double)
                .Add(", ")
                .Value(box.MinY, NpgsqlDbType.Double)
                .Add(", ")
                .Value(box.MaxX, NpgsqlDbType.Double)
                .Add(", ")
                .Value(box.MaxY, NpgsqlDbType.Double)
                .Add(")");
        }
        else
        {
            sql.Add(geometry).Add(" IS NOT NULL");
        }

        foreach (var filter in new[] { query.Layer.Definition.Filter, query.Filter })
        {
            if (filter is not null)
            {
                sql.Add("\n  AND ");
                FilterSql.Append(sql, filter, table);
            }
        }

        if (rules[^1].Condition >= 0)
        {
            // No rule takes everything: a row without a rule is not drawn and not read.
            sql.Add("\n  AND (");
            for (var i = 0; i < rules.Count; i++)
            {
                sql.Add(i == 0 ? "" : " OR ");
                FilterSql.Append(sql, query.Layer.Conditions[rules[i].Condition], table);
            }

            sql.Add(")");
        }
    }
}
