using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Mapvolt.Core;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tables;

internal sealed record IndexInfo(bool IsUnique, bool IsSpatial, ImmutableArray<string> Columns);

/// <summary>Whose system an SRID is, and its number there, as the database has them.</summary>
internal sealed record SridAuthority(string? Name, int? Number);

/// <summary>What a survey asks first. See <see cref="CatalogSql.DraftCounts"/>.</summary>
internal sealed record DraftCounts(
    bool IsPowerful,
    bool WideRights,
    bool HasSchema,
    bool HasPostGis,
    long Tables,
    long Partitions
);

/// <summary>One column of the listing of a survey. See <see cref="CatalogSql.DraftColumns"/>.</summary>
internal sealed record DraftColumn(
    string Schema,
    string Table,
    string Name,
    bool IsGeography,
    string PostGisSchema,
    int Typmod,
    bool IsReadable,
    bool RightsOnColumns,
    bool RowSecurity
)
{
    public bool IsSurface => GeometryTypmod.Kind(Typmod) is "PolyhedralSurface" or "Triangle" or "Tin";
}

/// <summary>
/// Reads the catalogs of PostgreSQL. Names of the document travel only as parameters here. Each statement runs in a
/// transaction of its own that begins READ ONLY, sent with it in one batch, so a function of a view cannot write.
/// </summary>
internal sealed partial class Catalog(NpgsqlConnection connection, CancellationToken ct)
{
    /// <summary>The last statement failed and left its transaction open, so the next batch ends it first.</summary>
    private bool _aborted;

    public async Task<TableInfo> FindTableAsync(LayerDefinition layer)
    {
        if (!SqlName.TryParseTable(layer.Table, out var schema, out var name))
        {
            throw Refuse(
                layer,
                $"the table name {layer.Table} cannot be read. Write schema.table, and put a name that contains a dot in double quotes"
            );
        }

        // The search path holds only pg_catalog, so a name without its schema means nothing.
        if (schema is null)
        {
            throw Refuse(
                layer,
                $"the table name {layer.Table} has no schema. Write schema.table, for example public.{layer.Table}"
            );
        }

        uint oid;
        string foundSchema;
        char kind;
        double rows;
        bool hasChildren;
        var found = await RunAsync(
                CatalogSql.Table,
                async reader =>
                    await reader.ReadAsync(ct).ConfigureAwait(false)
                        ? (
                            reader.GetFieldValue<uint>(0),
                            reader.GetString(1),
                            reader.GetString(2)[0],
                            reader.GetDouble(3),
                            reader.GetBoolean(4)
                        )
                        : ((uint, string, char, double, bool)?)null,
                name,
                schema
            )
            .ConfigureAwait(false);
        if (found is null)
        {
            throw Refuse(layer, $"there is no table or view {layer.Table}. Check the spelling; capital letters count");
        }

        (oid, foundSchema, kind, rows, hasChildren) = found.Value;
        var (columns, shapes) = await ColumnsAsync(oid).ConfigureAwait(false);
        return new TableInfo(
            oid,
            foundSchema,
            name,
            kind switch
            {
                'v' => TableKind.View,
                'm' => TableKind.MaterialisedView,
                'f' => TableKind.Foreign,
                'p' => TableKind.Partitioned,
                _ => TableKind.Table,
            },
            hasChildren,
            rows,
            columns,
            ChooseGeometry(layer, $"{foundSchema}.{name}", columns, shapes)
        );
    }

    /// <summary>What a survey asks first. It reads only the catalogs, no table.</summary>
    public Task<DraftCounts> DraftCountsAsync(string? schema) =>
        RunAsync(
            CatalogSql.DraftCounts,
            async reader =>
            {
                await reader.ReadAsync(ct).ConfigureAwait(false);
                bool Is(int column) => reader.GetBoolean(column);
                return new DraftCounts(Is(0), Is(1), Is(2), Is(3), reader.GetInt64(4), reader.GetInt64(5));
            },
            schema
        );

    /// <summary>In the order of the database: schema, table, place of the column. One more than the limit: it was cut.</summary>
    public Task<List<DraftColumn>> DraftColumnsAsync(string? schema) =>
        RunAsync(
            CatalogSql.DraftColumns,
            async reader =>
            {
                string Text(int column) => reader.GetString(column);
                bool Is(int column) => reader.GetBoolean(column);
                var found = new List<DraftColumn>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var (isGeography, typmod) = (Text(3) == "geography", reader.GetInt32(5));
                    found.Add(new(Text(0), Text(1), Text(2), isGeography, Text(4), typmod, Is(6), Is(7), Is(8)));
                }

                return found;
            },
            schema
        );

    /// <summary>Usable indexes, the primary key first. Unique means here: usable as a key, so without NULL.</summary>
    public async Task<ImmutableArray<IndexInfo>> IndexesAsync(TableInfo table, HashSet<string> unreadable)
    {
        var found = ImmutableArray.CreateBuilder<IndexInfo>();
        var nullable = new List<bool>();
        await RunAsync(
                CatalogSql.Indexes,
                async reader =>
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        found.Add(
                            new IndexInfo(
                                reader.GetBoolean(0),
                                reader.GetBoolean(1),
                                [.. reader.GetFieldValue<string[]>(3)]
                            )
                        );
                        nullable.Add(!reader.GetBoolean(2));
                    }

                    return true;
                },
                table.Oid
            )
            .ConfigureAwait(false);
        for (var i = 0; i < found.Count; i++)
        {
            if (found[i].IsUnique && nullable[i])
            {
                // In a table a NULL can come at any time. A materialised view keeps its rows until the next refresh.
                // Nothing is proven about a column that may not be read, and the layer may not need it.
                var proven =
                    table.Kind == TableKind.MaterialisedView
                    && !found[i].Columns.Any(unreadable.Contains)
                    && !await ScalarAsync<bool>(CatalogSql.HasNull(table, found[i].Columns)).ConfigureAwait(false);
                found[i] = found[i] with { IsUnique = proven };
            }
        }

        return found.ToImmutable();
    }

    /// <summary>
    /// The planner's estimate, or -1 if its answer is not understood. Good enough for views, foreign tables and tables
    /// that were never analysed.
    /// </summary>
    public async Task<long> EstimateRowsAsync(TableInfo table) =>
        RowsOf(await ScalarAsync<string>(CatalogSql.EstimateRows(table)).ConfigureAwait(false));

    /// <summary>The rows in the first line of a plan. Only its end counts: an extension can name the node as it likes.</summary>
    internal static long RowsOf(string? line)
    {
        var match = NodeEnd().Match(line ?? "");
        if (!match.Success)
        {
            return -1;
        }

        // The planner counts in double, and a large join has more rows than a long can hold.
        var rows = double.Parse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
        return rows >= long.MaxValue ? long.MaxValue : (long)rows;
    }

    [GeneratedRegex(@"\(cost=[0-9.]+ rows=([0-9]+) width=[0-9]+\)\z", RegexOptions.CultureInvariant)]
    private static partial Regex NodeEnd();

    /// <summary>
    /// False: the type of a column has no order, as json, xml and point have none. PostgreSQL answers for the order that a
    /// page will ask for. Only a function missing at a place of our own statement counts: one missing inside a function
    /// that computes the key is a fault of that function.
    /// </summary>
    public async Task<bool> HasOrderAsync(TableInfo table, ImmutableArray<string> key)
    {
        try
        {
            await ScalarAsync<string>(CatalogSql.KeyOrder(table, key)).ConfigureAwait(false);
            return true;
        }
        catch (PostgresException error)
            when (error is { SqlState: PostgresErrorCodes.UndefinedFunction, Position: > 0 })
        {
            return false;
        }
    }

    /// <summary>Plans the columns that the layer reads, with the schema of PostGIS. It reads no row.</summary>
    public Task PlanColumnsAsync(TableInfo table, IReadOnlyList<string> columns) =>
        RunAsync(CatalogSql.PlanColumns(table, columns), _ => Task.FromResult(true));

    /// <summary>Whether every role may create objects in the schema, and up to six roles outside the trust boundary that may.</summary>
    public Task<(bool EveryRole, string[]? Roles)> SchemaWritersAsync(string schema) =>
        RunAsync(
            CatalogSql.SchemaWriters,
            async reader =>
                await reader.ReadAsync(ct).ConfigureAwait(false)
                    ? (reader.GetBoolean(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<string[]>(1))
                    : (false, null),
            schema
        );

    /// <summary>The different SRIDs among the first 1,000 geometries: for columns whose type does not say it.</summary>
    public async Task<int[]> SampleSridsAsync(TableInfo table) =>
        await ScalarAsync<int[]>(CatalogSql.SampleSrids(table)).ConfigureAwait(false) ?? [];

    /// <summary>Null: PostGIS has no row for this SRID.</summary>
    public Task<SridAuthority?> SridAuthorityAsync(TableInfo table, int srid) =>
        RunAsync(
            CatalogSql.SridAuthority(table),
            async reader =>
                await reader.ReadAsync(ct).ConfigureAwait(false)
                    ? new SridAuthority(
                        reader.IsDBNull(0) ? null : reader.GetString(0),
                        reader.IsDBNull(1) ? null : reader.GetInt32(1)
                    )
                    : null,
            srid
        );

    public async Task<bool> AllPartitionsHaveSpatialIndexAsync(TableInfo table) =>
        await ScalarAsync<bool>(CatalogSql.PartitionsWithSpatialIndex, table.Oid, table.GeometryColumn.Name)
            .ConfigureAwait(false);

    /// <summary>The names of the columns that the user of the connection may not read, and <c>ctid</c>.</summary>
    public async Task<HashSet<string>> UnreadableColumnsAsync(TableInfo table)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        await RunAsync(
                CatalogSql.UnreadableColumns,
                async reader =>
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        found.Add(reader.GetString(0));
                    }

                    return true;
                },
                table.Oid
            )
            .ConfigureAwait(false);
        return found;
    }

    /// <summary>Null without statistics. PostGIS 3.7 refuses a column whose type is a domain over geometry.</summary>
    public Task<Box?> EstimatedExtentAsync(TableInfo table) =>
        RunAsync(
            CatalogSql.EstimatedExtentBatch(table),
            2,
            ReadBoxAsync,
            [table.Schema, table.Name, table.GeometryColumn.Name]
        );

    /// <summary>False once the driver closed the connection after an error that it does not recover from.</summary>
    public bool IsOpen => connection.State == System.Data.ConnectionState.Open;

    public Task<Box?> ExactExtentAsync(TableInfo table) => RunAsync(CatalogSql.ExactExtent(table), ReadBoxAsync);

    public static MapvoltException Refuse(
        LayerDefinition layer,
        string text,
        ErrorKind kind = ErrorKind.InvalidParameter,
        Exception? cause = null
    ) => new(kind, $"Layer {layer.Name}: {text}.", cause);

    /// <summary>
    /// The user of the connection may not read the table. PostgreSQL has one code for a missing right on the schema
    /// and on the table, and its message follows the language of the server, so the text names both rights.
    /// </summary>
    public static MapvoltException RefuseUnreadable(LayerDefinition layer, TableInfo table, PostgresException cause)
    {
        var behind =
            table.Kind == TableKind.View
                ? ". A view with security_invoker needs the same for the tables that it reads"
                : "";
        // Every statement names the schema of PostGIS, so the right on it counts as well.
        var postGis =
            table.GeometryColumn.Geometry?.Schema is { } schema && schema != table.Schema
                ? $", and USAGE on schema {SqlName.Quote(schema)}, which holds PostGIS"
                : "";
        return Refuse(
            layer,
            $"the database does not let this server read {table.Schema}.{table.Name}. Grant the user of the connection "
                + $"USAGE on schema {SqlName.Quote(table.Schema)} and SELECT on {table.QuotedName}{postGis}{behind}",
            cause: cause
        );
    }

    /// <summary>
    /// A function that the table or view calls fails with the search path of the server: a name inside it that the
    /// database does not find. PostgreSQL's message may quote the body, so it stays in the cause.
    /// </summary>
    public static MapvoltException RefuseFunction(LayerDefinition layer, TableInfo table, PostgresException cause) =>
        Refuse(
            layer,
            $"{table.Schema}.{table.Name} calls a function that fails with the search path pg_catalog, which Mapvolt "
                + "always uses and psql usually does not. For PostgreSQL's message, which names the function, run in "
                + "psql as the database role of this source: BEGIN READ ONLY; SET LOCAL search_path = pg_catalog, "
                + $"pg_temp; SELECT * FROM {table.QuotedName} LIMIT 1; ROLLBACK; This shows the error in most cases, "
                + "but not when the function fails only for some rows. Then write the schema of each name in that "
                + "function that lacks one, or give the function its own search path with ALTER FUNCTION ... SET "
                + "search_path",
            cause: cause
        );

    /// <summary>
    /// The columns, with the type modifier of each geometry column. Every one is decoded and none is refused: only the
    /// column that the layer uses can be.
    /// </summary>
    private Task<(ImmutableArray<ColumnInfo>, Dictionary<string, (int Typmod, string Schema)>)> ColumnsAsync(
        uint oid
    ) =>
        RunAsync(
            CatalogSql.Columns,
            async reader =>
            {
                var found = ImmutableArray.CreateBuilder<ColumnInfo>();
                var shapes = new Dictionary<string, (int Typmod, string Schema)>(StringComparer.Ordinal);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var (name, type, inCatalog) = (reader.GetString(0), reader.GetString(2), reader.GetBoolean(6));
                    var kind = reader.GetString(3)[0];
                    var (columnClass, attribute) = Classify(type, kind, inCatalog);
                    GeometryType? geometry = null;
                    if (columnClass is ColumnClass.Geometry or ColumnClass.Geography)
                    {
                        shapes[name] = (reader.GetInt32(4), reader.GetString(7));
                    }

                    if (columnClass == ColumnClass.Geometry)
                    {
                        geometry = Decoded(shapes[name].Typmod, shapes[name].Schema);
                    }

                    found.Add(
                        new ColumnInfo(
                            name,
                            columnClass,
                            attribute,
                            type,
                            reader.GetBoolean(1),
                            geometry,
                            reader.GetBoolean(8),
                            // The kind is that of the type after its domains.
                            IsEnum: kind == 'e'
                        )
                        {
                            IsNondeterministic = reader.GetBoolean(5),
                            InCatalog = inCatalog,
                        }
                    );
                }

                return (found.ToImmutable(), shapes);
            },
            oid
        );

    /// <summary>
    /// Says how a column of this type is read. A role that is not a superuser can make an enum, a composite or a range
    /// with any name, also <c>int4</c> or <c>geometry</c>, but not a base type. So a built-in name counts only in
    /// <c>pg_catalog</c> (<paramref name="inCatalog"/>), and <c>geometry</c>, <c>geography</c> and <c>citext</c>, which
    /// may live in any schema, count only as base types (<paramref name="typeKind"/> is <c>b</c>).
    /// Anything else is text by cast if it is an enum, and otherwise not read.
    /// </summary>
    internal static (ColumnClass, AttributeType) Classify(string type, char typeKind, bool inCatalog)
    {
        if (typeKind == 'b')
        {
            switch (type)
            {
                case "geometry":
                    return (ColumnClass.Geometry, AttributeType.Bytes);
                case "geography":
                    return (ColumnClass.Geography, AttributeType.Bytes);
                case "citext":
                    return (ColumnClass.TextByCast, AttributeType.Text);
            }
        }

        if (inCatalog)
        {
            switch (type)
            {
                case "int2" or "int4":
                    return (ColumnClass.Integer, AttributeType.Int32);
                case "int8":
                    return (ColumnClass.Integer, AttributeType.Int64);
                case "float4":
                    return (ColumnClass.Real, AttributeType.Double);
                case "float8":
                    return (ColumnClass.Double, AttributeType.Double);
                case "numeric":
                    return (ColumnClass.Decimal, AttributeType.Decimal);
                case "bool":
                    return (ColumnClass.Boolean, AttributeType.Boolean);
                case "text" or "varchar" or "bpchar" or "name":
                    return (ColumnClass.Text, AttributeType.Text);
                case "date":
                    return (ColumnClass.Date, AttributeType.Date);
                case "time":
                    return (ColumnClass.Time, AttributeType.Time);
                case "timestamp":
                    return (ColumnClass.Timestamp, AttributeType.LocalDateTime);
                case "timestamptz":
                    return (ColumnClass.TimestampWithZone, AttributeType.Instant);
                case "interval":
                    return (ColumnClass.Other, AttributeType.Duration);
                case "uuid":
                    return (ColumnClass.Uuid, AttributeType.Text);
                case "bytea":
                    return (ColumnClass.Other, AttributeType.Bytes);
                case "json" or "jsonb":
                    return (ColumnClass.Other, AttributeType.Json);
            }
        }

        return (typeKind == 'e' ? ColumnClass.TextByCast : ColumnClass.Other, AttributeType.Text);
    }

    /// <summary>
    /// The declared type of a geometry column, decoded from its type modifier. A modifier that this server cannot read
    /// is refused. <paramref name="table"/> is schema.name, <paramref name="schema"/> that of the geometry type.
    /// </summary>
    internal static GeometryType Geometry(LayerDefinition layer, string table, string column, int typmod, string schema)
    {
        var srid = GeometryTypmod.Srid(typmod);
        var kind = GeometryTypmod.Kind(typmod);
        var check = string.Create(
            CultureInfo.InvariantCulture,
            $"PostGIS 3 does not write such a column. Check it with \\d {table} in psql, and report it if PostGIS made it"
        );
        if (srid is < 0 or > 999999)
        {
            // The SRID goes into the statements as a literal.
            throw Refuse(
                layer,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"column {column} of table {table} has the SRID {srid}, and SRIDs go from 0 to 999999, so this server cannot read it (type modifier {typmod}). {check}"
                )
            );
        }

        if (kind == GeometryTypmod.InvalidKind)
        {
            throw Refuse(
                layer,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"column {column} of table {table} has a geometry kind that this server does not know (type modifier {typmod}). {check}"
                )
            );
        }

        if (kind == "NurbsCurve")
        {
            // No reader here, and no form in TWKB.
            throw Refuse(
                layer,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"column {column} of table {table} has the geometry kind NurbsCurve, which this server cannot read (type modifier {typmod}). Leave this layer out, or create {ViewAdvice.View($"the column converted to lines, for example {SqlName.Quote(schema)}.ST_CurveToLine({SqlName.Quote(column)}) AS geom")}"
                )
            );
        }

        return Decoded(typmod, schema);
    }

    /// <summary>The declared type, for any modifier. Without one a column takes everything, also Z and M.</summary>
    private static GeometryType Decoded(int typmod, string schema) =>
        new(
            GeometryTypmod.Kind(typmod).ToUpperInvariant(),
            GeometryTypmod.Srid(typmod),
            GeometryTypmod.Dims(typmod) is null or > 2
        )
        {
            Schema = schema,
        };

    /// <summary>
    /// The chosen column is the one whose type modifier is checked. <paramref name="shapes"/> holds the type modifier of
    /// each geometry and geography column and the schema of its type.
    /// </summary>
    private static ColumnInfo ChooseGeometry(
        LayerDefinition layer,
        string table,
        ImmutableArray<ColumnInfo> columns,
        Dictionary<string, (int Typmod, string Schema)> shapes
    )
    {
        ColumnInfo Checked(ColumnInfo column) =>
            column with
            {
                Geometry = Geometry(layer, table, column.Name, shapes[column.Name].Typmod, shapes[column.Name].Schema),
            };

        var geometries = columns.Where(c => c.Class == ColumnClass.Geometry).ToArray();
        if (layer.Geometry is { } wanted)
        {
            var named = columns.FirstOrDefault(c => c.Name == wanted);
            return named switch
            {
                null => throw Refuse(layer, $"table {table} has no column {wanted}. Change geometry"),
                { Class: ColumnClass.Geometry } => Checked(named),
                { Class: ColumnClass.Geography } => throw RefuseGeography(
                    layer,
                    table,
                    named,
                    shapes[named.Name].Schema
                ),
                _ => throw Refuse(layer, $"column {wanted} of table {table} is not a geometry. Change geometry"),
            };
        }

        return geometries.Length switch
        {
            1 => Checked(geometries[0]),
            0 when columns.FirstOrDefault(c => c.Class == ColumnClass.Geography) is { } geography =>
                throw RefuseGeography(layer, table, geography, shapes[geography.Name].Schema),
            0 => throw Refuse(layer, $"table {table} has no geometry column"),
            _ => throw Refuse(
                layer,
                $"table {table} has several geometry columns. Name one with geometry: "
                    + string.Join(" or ", geometries.Select(c => c.Name))
            ),
        };
    }

    /// <summary>
    /// Section 4 of the specification: the text holds the index and the view to create. It names no other column of the
    /// table: whoever runs it must choose what may be public.
    /// </summary>
    private static MapvoltException RefuseGeography(
        LayerDefinition layer,
        string table,
        ColumnInfo geography,
        string postGisSchema
    )
    {
        var dot = table.IndexOf('.', StringComparison.Ordinal);
        string schema = SqlName.Quote(table[..dot]),
            name = table[(dot + 1)..];
        var from = $"{schema}.{SqlName.Quote(name)}";
        var view = $"{schema}.{SqlName.Quote(name + "_map")}";
        var shape = $"{SqlName.Quote(geography.Name)}::{SqlName.Quote(postGisSchema)}.geometry";
        return Refuse(
            layer,
            $"column {geography.Name} of table {table} has the type geography, which is not supported. As the owner of "
                + $"the table, run: CREATE INDEX ON {from} USING gist (({shape})); "
                + $"CREATE VIEW {view} WITH (security_invoker = true) AS "
                + $"SELECT <key>, <columns>, {shape} AS geom FROM {from}; GRANT SELECT ON {view} TO <user>; "
                + "Then use the view as table. <key> is a column that is unique and never NULL, <columns> are the other "
                + "columns that may be public, <user> is the user of the connection. "
                + ViewAdvice.End,
            ErrorKind.UnsupportedOperation
        );
    }

    private async Task<Box?> ReadBoxAsync(NpgsqlDataReader reader) =>
        await reader.ReadAsync(ct).ConfigureAwait(false) && !reader.IsDBNull(0)
            ? new Box(reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3))
            : null;

    private Task<T?> ScalarAsync<T>(string sql, params object?[] values) =>
        RunAsync(
            sql,
            async reader =>
                await reader.ReadAsync(ct).ConfigureAwait(false) && !reader.IsDBNull(0)
                    ? reader.GetFieldValue<T>(0)
                    : default,
            values
        );

    private Task<T> RunAsync<T>(string sql, Func<NpgsqlDataReader, Task<T>> read, params object?[] values) =>
        RunAsync(["BEGIN READ ONLY", sql, "COMMIT"], 1, read, values);

    /// <summary>
    /// One round trip: the commands, of which <paramref name="statement"/> takes the values and gives the rows. After a
    /// failure the transaction stays aborted, so the next batch begins with ROLLBACK. Without a failure there is none,
    /// and PostgreSQL has nothing to warn about.
    /// </summary>
    private async Task<T> RunAsync<T>(
        ImmutableArray<string> commands,
        int statement,
        Func<NpgsqlDataReader, Task<T>> read,
        object?[] values
    )
    {
        await using var batch = new NpgsqlBatch(connection);
        if (_aborted)
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand("ROLLBACK"));
        }

        for (var i = 0; i < commands.Length; i++)
        {
            var command = new NpgsqlBatchCommand(commands[i]);
            if (i == statement)
            {
                foreach (var value in values)
                {
                    command.Parameters.Add(Parameter(value));
                }
            }

            batch.BatchCommands.Add(command);
        }

        _aborted = true;
        T result;
        await using (var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            result = await read(reader).ConfigureAwait(false);
        }

        _aborted = false; // the reader ran the rest of the batch, COMMIT included
        return result;
    }

    private static NpgsqlParameter Parameter(object? value) =>
        value switch
        {
            uint oid => new NpgsqlParameter<uint> { TypedValue = oid, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Oid },
            _ => new NpgsqlParameter
            {
                Value = value is null ? DBNull.Value : Convert.ToString(value, CultureInfo.InvariantCulture),
                NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text,
            },
        };
}
