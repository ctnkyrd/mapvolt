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

    /// <summary>Not a map: the rows come in their order.</summary>
    None,
}

/// <summary>The statement for one query: a layer of a map, a page of features or their number.</summary>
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

    /// <summary>False: the statement gives no geometry and no rule, only the columns with text.</summary>
    public bool HasGeometry { get; init; } = true;

    /// <summary>The number of columns with text, which come last. A map has none.</summary>
    public int TextColumns { get; init; }

    /// <summary>
    /// Null: no rule is active at this scale, so there is nothing to read.
    /// </summary>
    public static MapQuery? Build(LayerQuery query, TableInfo table, GeometryEncoding transfer) =>
        query.Purpose switch
        {
            QueryPurpose.Map => BuildMap(query, table, transfer),
            QueryPurpose.Features => FeatureSql.Page(query, table),
            QueryPurpose.Count => FeatureSql.Count(query, table),
            _ => throw new NotSupportedException($"{query.Purpose} is built with a later work package."),
        };

    private static MapQuery? BuildMap(LayerQuery query, TableInfo table, GeometryEncoding transfer)
    {
        var rules = ActiveRules(query.Style, query.ScaleDenominator);
        if (rules.Count == 0)
        {
            return null;
        }

        var facts = query.Layer.Facts;
        var digits =
            transfer == GeometryEncoding.Twkb ? Digits(query.Tolerance, Reach(facts.Crs.AreaOfUse, query.Box)) : null;
        var ps = PostGis(table.GeometryColumn);
        var sql = new SqlText();
        sql.Add("SELECT ");
        if (digits is { } number)
        {
            // All six arguments, so that no function of the same name with fewer can be chosen instead.
            sql.Add(ps).Add(".ST_AsTWKB(");
            AppendGeometry(sql, table.GeometryColumn, query.Tolerance, facts.Crs);
            sql.Add(", ")
                .Value(number, NpgsqlDbType.Integer)
                .Add(", NULL::pg_catalog.int4, NULL::pg_catalog.int4, NULL::pg_catalog.bool, NULL::pg_catalog.bool)");
        }
        else
        {
            sql.Add(ps).Add(".ST_AsBinary(");
            AppendGeometry(sql, table.GeometryColumn, query.Tolerance, facts.Crs);
            sql.Add(")");
        }

        sql.Add(",\n       ");
        AppendRule(sql, rules, query.Layer, table);
        var key = AppendKey(sql, facts, table);
        sql.Add("\n").Add(table.From(facts.Key));
        AppendConditions(sql, query, table);
        if (rules[^1].Condition >= 0)
        {
            AppendAnyRule(sql, query, rules, table);
        }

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
    /// Null: more digits than TWKB has, so the request reads WKB. A vertex beyond the box can move by up to 6e-8 of its
    /// coordinate more.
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

    /// <summary>Data can lie beyond the area of use of its system, and a map then asks for it there: the box around both.</summary>
    private static Box Reach(Box area, Box? asked) =>
        asked is { } box
            ? new Box(
                Math.Min(area.MinX, box.MinX),
                Math.Min(area.MinY, box.MinY),
                Math.Max(area.MaxX, box.MaxX),
                Math.Max(area.MaxY, box.MaxY)
            )
            : area;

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
    /// The quoted schema of the geometry type, which holds the PostGIS of this column. Every call of PostGIS names it,
    /// so that no function of the same name elsewhere in the search path runs.
    /// </summary>
    public static string PostGis(ColumnInfo geometry) => SqlName.Quote(geometry.Geometry!.Schema);

    /// <summary>
    /// The column as the geometry type itself. A domain over it could have functions and operators of its own that
    /// would match better than those of PostGIS.
    /// </summary>
    public static string Geometry(ColumnInfo geometry) =>
        $"{SqlName.Quote(geometry.Name)}::{PostGis(geometry)}.geometry";

    /// <summary>
    /// The column itself if its type allows nothing else. Otherwise curves are made straight, collections are
    /// sorted by kind, and surfaces give NULL: one of them would make ST_AsTWKB fail the whole query. A collection that
    /// would lose a part, which is a triangle or a TIN, counts as a surface.
    /// </summary>
    public static void AppendGeometry(SqlText sql, ColumnInfo column, double tolerance, Crs crs)
    {
        var type = column.Geometry!;
        var ps = PostGis(column);
        var name = Geometry(column);
        // First of all: ST_CollectionExtract gives its empty results without Z, and ST_Collect refuses the mixture.
        var flat = type.MayHaveZOrM ? $"{ps}.ST_Force2D({name})" : name;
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
            var straight = $"{ps}.ST_CurveToLine({flat}, {sql.Parameter(deviation, NpgsqlDbType.Double)}, 1, 1)";
            // OPERATOR forms share one precedence, so the sum has its parentheses.
            sql.Add(
                $$"""
                CASE WHEN {{ps}}.ST_GeometryType({{name}}) OPERATOR(pg_catalog.=) ANY ('{ST_Point,ST_LineString,ST_Polygon,ST_MultiPoint,ST_MultiLineString,ST_MultiPolygon}'::pg_catalog.text[])
                                 THEN {{flat}}
                                 WHEN {{ps}}.ST_GeometryType({{name}}) OPERATOR(pg_catalog.=) ANY ('{ST_CircularString,ST_CompoundCurve,ST_CurvePolygon,ST_MultiCurve,ST_MultiSurface}'::pg_catalog.text[])
                                 THEN {{straight}}
                                 WHEN {{ps}}.ST_GeometryType({{name}}) OPERATOR(pg_catalog.=) 'ST_GeometryCollection'
                                  AND {{ps}}.ST_NPoints({{straight}}) OPERATOR(pg_catalog.=) (({{ps}}.ST_NPoints({{ps}}.ST_CollectionExtract({{straight}}, 1)) OPERATOR(pg_catalog.+) {{ps}}.ST_NPoints({{ps}}.ST_CollectionExtract({{straight}}, 2))) OPERATOR(pg_catalog.+) {{ps}}.ST_NPoints({{ps}}.ST_CollectionExtract({{straight}}, 3)))
                                 THEN {{ps}}.ST_Collect(ARRAY[
                                   {{ps}}.ST_CollectionExtract({{straight}}, 1),
                                   {{ps}}.ST_CollectionExtract({{straight}}, 2),
                                   {{ps}}.ST_CollectionExtract({{straight}}, 3)]) END
                """
            );
        }
    }

    /// <summary>
    /// The value of a column as text. A cast to text could run a function of the owner of the type, so only a type of
    /// PostgreSQL's own is cast. Any other is written by the output function of its type. format gives '' for NULL, so
    /// NULL is kept apart, also for NOT.
    /// </summary>
    public static string AsText(ColumnInfo column)
    {
        var name = SqlName.Quote(column.Name);
        return column.InCatalog
            ? $"{name}::pg_catalog.text"
            : $"CASE WHEN {name} IS NULL THEN NULL ELSE pg_catalog.format('%s', {name}) END";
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
                AppendOwn(sql, layer.Conditions[condition], table);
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
            sql.Add(
                column.Class is ColumnClass.Integer or ColumnClass.Text ? SqlName.Quote(only)
                // The output function of enums, called with no cast and no format, which cost much on large maps. It
                // takes no domain, so a domain over an enum keeps the form of every other type. Both are strict, so
                // NULL stays NULL.
                : column is { IsEnum: true, IsDomain: false }
                    ? $"pg_catalog.textin(pg_catalog.enum_out({SqlName.Quote(only)}))"
                : AsText(column)
            );
            return column.Class == ColumnClass.Integer ? SortKey.Integer : SortKey.Text;
        }

        // The text of a record comes from the output functions of its parts, so no cast of a part runs.
        sql.Add("ROW(").Add(string.Join(", ", facts.Key.Select(SqlName.Quote))).Add(")::pg_catalog.text");
        return SortKey.Text;
    }

    /// <summary>
    /// WHERE with the filter of the layer, the one of the request and the box. Every statement that reads rows for a
    /// client gets them here, so none can forget the filter of the layer.
    /// </summary>
    public static void AppendConditions(SqlText sql, LayerQuery query, TableInfo table)
    {
        var first = true;
        SqlText Next()
        {
            sql.Add(first ? "\nWHERE " : "\n  AND ");
            first = false;
            return sql;
        }

        var isMap = query.Purpose == QueryPurpose.Map;
        if (isMap && query.Box is { } picture)
        {
            AppendBox(Next(), table.GeometryColumn, picture);
        }
        else if (isMap)
        {
            Next().Add(SqlName.Quote(table.GeometryColumn.Name)).Add(" IS NOT NULL");
        }

        foreach (var (filter, asked) in new[] { (query.Layer.Definition.Filter, false), (query.Filter, true) })
        {
            if (filter is not null)
            {
                // In parentheses, whatever it is: an OR without them would open the filter of the layer. The
                // conditions of a map come from the document, which has no OR.
                Next().Add(isMap ? "" : "(");
                if (asked)
                {
                    FilterSql.Append(sql, filter, table, asked: true);
                }
                else
                {
                    AppendOwn(sql, filter, table);
                }

                sql.Add(isMap ? "" : ")");
            }
        }

        if (!isMap && query.Box is { } box)
        {
            AppendShapeInBox(Next(), table, box);
        }

        if (first)
        {
            Next().Add("true");
        }
    }

    /// <summary>&amp;&amp; compares boxes only and does not look at the SRID.</summary>
    /// <summary>
    /// The shape itself has a point in the box or on its edge; a map only asks for the box of the shape. The first test
    /// is for the index and for NULL. The second keeps shapes beyond about 1e38 away from GEOS, which fails on a line to
    /// infinity, also on a row that the layer hides. ST_Envelope makes a point or a line of a box without area. A
    /// column type without an SRID takes rows with any or none, so then both sides are SRID 0.
    /// </summary>
    public static void AppendShapeInBox(SqlText sql, TableInfo table, Box box)
    {
        if (
            !(
                double.IsFinite(box.MinX)
                && double.IsFinite(box.MinY)
                && double.IsFinite(box.MaxX)
                && double.IsFinite(box.MaxY)
            )
        )
        {
            // With an infinite corner PostGIS misses points inside without a word, and NaN is an error of the database.
            throw new MapvoltException(
                ErrorKind.InvalidParameter,
                "A condition is not valid: a box needs finite numbers."
            );
        }

        var ps = PostGis(table.GeometryColumn);
        var geometry = Geometry(table.GeometryColumn);
        // Never negative: the inspection refuses an SRID outside 0 to 999999.
        var srid = table.GeometryColumn.Geometry!.Srid.ToString(CultureInfo.InvariantCulture);
        string x1 = sql.Parameter(box.MinX, NpgsqlDbType.Double),
            y1 = sql.Parameter(box.MinY, NpgsqlDbType.Double),
            x2 = sql.Parameter(box.MaxX, NpgsqlDbType.Double),
            y2 = sql.Parameter(box.MaxY, NpgsqlDbType.Double);
        var envelope = $"{ps}.ST_MakeEnvelope({x1}, {y1}, {x2}, {y2}, {srid})";
        var shape = srid == "0" ? $"{ps}.ST_SetSRID({geometry}, 0)" : geometry;
        // A minus in front of a number would be an operator of the search path, so the numbers are typed texts.
        const string far = "'1e38'::pg_catalog.float8";
        const string near = "'-1e38'::pg_catalog.float8";
        sql.Add(
            $"({geometry} OPERATOR({ps}.&&) {envelope} AND {geometry} OPERATOR({ps}.@) "
                + $"{ps}.ST_MakeEnvelope({near}, {near}, {far}, {far}, {srid}) "
                + $"AND {ps}.ST_Intersects({shape}, {ps}.ST_Envelope({envelope})))"
        );
    }

    /// <summary>
    /// A condition of the document. The inspection builds the filter of the layer and the conditions of its styles in
    /// the same way. A refusal here means that the table has changed since. The client is told neither that its request
    /// is wrong nor what the condition says.
    /// </summary>
    private static void AppendOwn(SqlText sql, RowFilter filter, TableInfo table)
    {
        try
        {
            FilterSql.Append(sql, filter, table);
        }
        catch (MapvoltException error) when (error.Kind == ErrorKind.InvalidParameter)
        {
            throw FilterSql.TableChanged(error);
        }
    }

    /// <summary>The SRID 0 of the box is the one of the shorter form: &amp;&amp; does not look at it.</summary>
    private static void AppendBox(SqlText sql, ColumnInfo geometry, Box box) =>
        sql.Add(Geometry(geometry))
            .Add($" OPERATOR({PostGis(geometry)}.&&) {PostGis(geometry)}.ST_MakeEnvelope(")
            .Value(box.MinX, NpgsqlDbType.Double)
            .Add(", ")
            .Value(box.MinY, NpgsqlDbType.Double)
            .Add(", ")
            .Value(box.MaxX, NpgsqlDbType.Double)
            .Add(", ")
            .Value(box.MaxY, NpgsqlDbType.Double)
            .Add(", 0)");

    /// <summary>No rule takes everything: a row without a rule is not drawn and not read.</summary>
    private static void AppendAnyRule(
        SqlText sql,
        LayerQuery query,
        List<(int Index, int Condition)> rules,
        TableInfo table
    )
    {
        sql.Add("\n  AND (");
        for (var i = 0; i < rules.Count; i++)
        {
            sql.Add(i == 0 ? "" : " OR ");
            AppendOwn(sql, query.Layer.Conditions[rules[i].Condition], table);
        }

        sql.Add(")");
    }
}
