using System.Collections.Immutable;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Queries;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tables;

/// <summary>The cause of a refusal, for a survey: the SRID of the table, or 0 if neither column nor rows say one.</summary>
internal sealed class SridException(int srid) : Exception
{
    public int Srid => srid;
}

/// <summary>The cause of a refusal, for a survey: no key, and rights on single columns only.</summary>
internal sealed class NoKeyException : Exception;

/// <summary>Compares a layer of the document with its table and collects the facts for it.</summary>
internal sealed class Inspector(IProjection projection, PostGisLimits limits)
{
    private static readonly int[] _readable = [3857, 4326];

    public async Task<LayerFacts> InspectAsync(Catalog catalog, LayerDefinition layer, TableInfo table)
    {
        var warnings = ImmutableArray.CreateBuilder<string>();
        CheckColumns(layer, table);

        var srid = await FindSridAsync(catalog, layer, table).ConfigureAwait(false);
        var crs = projection.Resolve(GeometryType.CrsIdOf(srid));
        var unreadable = await catalog.UnreadableColumnsAsync(table).ConfigureAwait(false);
        var indexes = await catalog.IndexesAsync(table, unreadable).ConfigureAwait(false);
        await CheckSpatialIndexAsync(catalog, table, indexes, warnings).ConfigureAwait(false);
        var (key, unique) = FindKey(layer, table, indexes, warnings);

        // Asked for every table, also where the statistics have the number: PostgreSQL checks here that the user may
        // read the table, and no other statement is sure to do that. A right on one column is enough for it, so the
        // columns are checked after it. EXPLAIN only plans, it reads no row.
        var planned = await catalog.EstimateRowsAsync(table).ConfigureAwait(false);
        CheckRights(layer, table, key, unreadable);

        // Planning shows a function of a view that fails with the search path of the server, and a missing right on the
        // schema of PostGIS, which every statement names. A column that may not be read has its own text above.
        await catalog
            .PlanColumnsAsync(
                table,
                [
                    .. ReadColumns(layer, table, key)
                        .Where(c => c.Name != table.GeometryColumn.Name && !unreadable.Contains(c.Name))
                        .Select(c => c.Name),
                ]
            )
            .ConfigureAwait(false);
        var forWfs = layer.Services.HasFlag(LayerServices.Wfs);
        if (forWfs && !key.IsEmpty && !await catalog.HasOrderAsync(table, key).ConfigureAwait(false))
        {
            warnings.Add(
                $"{InspectionWarnings.KeyWithoutOrder}{string.Join(", ", key)}) of {table.Schema}.{table.Name} has a column "
                    + "whose type has no order, such as json, xml or point, so the layer cannot be offered over WFS. "
                    + "Name another key."
            );
            (key, unique) = ([], false);
            CheckRights(layer, table, key, unreadable); // a map then reads the place of each row
        }
        else if (!unique && !key.IsEmpty)
        {
            warnings.Add(
                $"{InspectionWarnings.KeyNotUnique}{string.Join(", ", key)}) is unique and never NULL"
                    + (forWfs ? ", so pages of WFS can repeat or skip rows with equal keys." : ".")
            );
        }

        var rows =
            table.CountedRows >= 0 && table.Kind is not (TableKind.View or TableKind.Foreign)
                ? (long)table.CountedRows
                : planned;
        if (table.CountedRows < 0 && table.Kind is not (TableKind.View or TableKind.Foreign))
        {
            warnings.Add(
                $"{InspectionWarnings.NoStatistics}{table.QuotedName}: row counts are guesses. "
                    + $"Run ANALYZE {table.QuotedName}."
            );
        }

        if (table.GeometryColumn.Geometry!.IsSurface)
        {
            warnings.Add(
                $"{InspectionWarnings.Surface}{table.GeometryColumn.Name} holds {table.GeometryColumn.Geometry.Name} "
                    + "surfaces, which are not drawn."
            );
        }

        ColumnInfo[] attributes =
        [
            .. table.Columns.Where(c => c.Class is not (ColumnClass.Geometry or ColumnClass.Geography)),
        ];
        if (layer.Properties is null && forWfs)
        {
            foreach (var hidden in attributes.Where(c => unreadable.Contains(c.Name)))
            {
                warnings.Add(
                    $"Layer {layer.Name}: {InspectionWarnings.UnreadableColumn}{SqlName.Quote(hidden.Name)}, so WFS does "
                        + "not publish it. Grant SELECT on it only if it may be public, or list the wanted columns in "
                        + "`properties`."
                );
            }
        }

        var postGis = table.GeometryColumn.Geometry.Schema;
        var (everyRole, roles) = await catalog.SchemaWritersAsync(postGis).ConfigureAwait(false);
        if (SchemaWritersWarning(layer.Name, postGis, everyRole, roles) is { } writers)
        {
            warnings.Add(writers);
        }

        // Nothing may be asked after this: the connection can be closed.
        var extent = layer.Extent ?? await FindExtentAsync(catalog, table, crs, rows, warnings).ConfigureAwait(false);
        return new LayerFacts(
            crs,
            table.GeometryColumn.Geometry.OnlyKind,
            key,
            unique,
            rows,
            extent,
            PolygonsOverlap: null,
            [
                .. attributes
                    .Where(c => !unreadable.Contains(c.Name))
                    .Select(c => new AttributeColumn(c.Name, c.Attribute)),
            ],
            warnings.ToImmutable(),
            table.GeometryColumn.Name,
            !table.GeometryColumn.Geometry.IsSingle
        );
    }

    /// <summary>
    /// The warning about roles outside the trust boundary that may create objects in the schema that holds PostGIS, or
    /// null when there is none. <paramref name="roles"/> is the list of the query, up to six names: a sixth only says
    /// that there are more. The names are written as SQL, so that the command can be pasted.
    /// </summary>
    internal static string? SchemaWritersWarning(
        string layer,
        string schema,
        bool everyRole,
        IReadOnlyList<string>? roles
    )
    {
        const int Shown = 5;
        var quoted = SqlName.Quote(schema);
        if (everyRole)
        {
            return $"Layer {layer}: {InspectionWarnings.EveryRole} create objects in schema {quoted}, which holds "
                + "PostGIS. One of them could add a function there that stops this layer. Check first that no "
                + $"application creates objects in this schema. Then run REVOKE CREATE ON SCHEMA {quoted} FROM PUBLIC;";
        }

        switch (roles)
        {
            case null or []:
                return null;
            case [var role]:
                return $"Layer {layer}: {InspectionWarnings.OneRole}{SqlName.Quote(role)} may create objects in "
                    + $"schema {quoted}, which holds PostGIS. It could add a function there that stops this layer. If "
                    + $"you do not trust it, run REVOKE CREATE ON SCHEMA {quoted} FROM {SqlName.Quote(role)};";
            default:
                var named =
                    string.Join(", ", roles.Take(Shown).Select(SqlName.Quote))
                    + (roles.Count > Shown ? " and others" : "");
                return $"Layer {layer}: {InspectionWarnings.SomeRoles}{named} may create objects in schema {quoted}, "
                    + "which holds PostGIS. Each of them could add a function there that stops this layer. If you do "
                    + "not trust one of them, "
                    + $"run REVOKE CREATE ON SCHEMA {quoted} FROM that role.";
        }
    }

    /// <summary>The columns that the layer reads: the geometry, the key, those of conditions, and those it publishes.</summary>
    private static IEnumerable<ColumnInfo> ReadColumns(
        LayerDefinition layer,
        TableInfo table,
        ImmutableArray<string> key
    )
    {
        var named = new HashSet<string>(
            key.Concat(ColumnsOf(layer.Filter))
                .Concat(
                    (layer.StyleConditions.IsDefault ? [] : layer.StyleConditions).SelectMany(c =>
                        ColumnsOf(c.Condition)
                    )
                )
                .Concat(layer.Properties ?? []),
            StringComparer.Ordinal
        );
        return table.Columns.Where(c =>
            named.Contains(c.Name)
            || (layer.Properties is null && c.Class is not (ColumnClass.Geometry or ColumnClass.Geography))
        );
    }

    private static void CheckColumns(LayerDefinition layer, TableInfo table)
    {
        foreach (var name in layer.Properties ?? [])
        {
            if (table.Find(name) is null)
            {
                throw Catalog.Refuse(
                    layer,
                    $"table {table.Schema}.{table.Name} has no column {name}. Change properties"
                );
            }
        }

        if (layer.Filter is { } filter)
        {
            CheckCondition(layer, "filter", filter, table);
        }

        foreach (var style in layer.StyleConditions.IsDefault ? [] : layer.StyleConditions)
        {
            CheckCondition(layer, $"style {style.Style}, rule {style.Rule + 1}", style.Condition, table);
        }
    }

    /// <summary>The one check for every condition of the document. A map builds its statement the same way.</summary>
    private static void CheckCondition(LayerDefinition layer, string place, RowFilter condition, TableInfo table)
    {
        try
        {
            FilterSql.Append(new SqlText(), condition, table);
        }
        catch (MapvoltException error)
        {
            throw new MapvoltException(error.Kind, $"Layer {layer.Name}, {place}: {error.Message}", error);
        }
    }

    /// <summary>The columns of the document and the key.</summary>
    private static void CheckRights(
        LayerDefinition layer,
        TableInfo table,
        ImmutableArray<string> key,
        HashSet<string> unreadable
    )
    {
        if (unreadable.Count == 0)
        {
            return;
        }

        string[] missing =
        [
            .. new[] { table.GeometryColumn.Name }
                .Concat(key)
                .Concat(ColumnsOf(layer.Filter))
                .Concat(
                    (layer.StyleConditions.IsDefault ? [] : layer.StyleConditions).SelectMany(c =>
                        ColumnsOf(c.Condition)
                    )
                )
                .Concat(layer.Properties ?? [])
                .Where(unreadable.Contains)
                .Distinct(StringComparer.Ordinal),
        ];
        if (missing.Length > 0)
        {
            throw Catalog.Refuse(
                layer,
                $"the database does not let this server read {(missing.Length == 1 ? "column" : "the columns")} "
                    + $"{string.Join(", ", missing)} of {table.Schema}.{table.Name}. Grant the user of the connection "
                    + $"SELECT ({string.Join(", ", missing.Select(SqlName.Quote))}) on {table.QuotedName}"
            );
        }

        if (key.IsEmpty && table.Kind is TableKind.Table or TableKind.Partitioned && unreadable.Contains("ctid"))
        {
            throw Catalog.Refuse(
                layer,
                $"{table.Schema}.{table.Name} has no key, so a map reads the place of each row, and the database does "
                    + "not let this server read it with rights on single columns. Name a key, or grant the user of "
                    + $"the connection SELECT on {table.QuotedName}",
                cause: new NoKeyException()
            );
        }
    }

    /// <summary>A box needs the geometry, which is always read. A new kind of condition must be added here.</summary>
    private static IEnumerable<string> ColumnsOf(RowFilter? filter) =>
        filter switch
        {
            null => [],
            AllOf all => all.Items.IsDefault ? [] : all.Items.SelectMany(ColumnsOf),
            Or any => any.Items.IsDefault ? [] : any.Items.SelectMany(ColumnsOf),
            Not not => ColumnsOf(not.Item),
            Compare compare => [compare.Column],
            AnyOf any => [any.Column],
            IsNull isNull => [isNull.Column],
            Like like => [like.Column],
            InBox => [],
            _ => throw new NotSupportedException($"The columns of a {filter.GetType().Name} are not known."),
        };

    private static async Task<int> FindSridAsync(Catalog catalog, LayerDefinition layer, TableInfo table)
    {
        var column = table.GeometryColumn.Name;
        var srid = table.GeometryColumn.Geometry!.Srid;
        if (srid == 0)
        {
            // The type does not say it, as in most views. The rows may.
            var found = await catalog.SampleSridsAsync(table).ConfigureAwait(false);
            if (found.Length > 1)
            {
                throw Catalog.Refuse(
                    layer,
                    $"column {column} of {layer.Table} mixes the SRIDs {string.Join(", ", found)}. "
                        + "Create a view that transforms all rows into one of them with ST_Transform"
                );
            }

            srid = found is [var only] ? only : 0;
        }

        if (srid == 0)
        {
            srid = layer.Srid
                ?? throw Catalog.Refuse(
                    layer,
                    $"column {column} of {layer.Table} has SRID 0, so its place on the earth is unknown. Set srid for this layer",
                    cause: new SridException(srid)
                );
        }
        else if (layer.Srid is { } wanted && wanted != srid)
        {
            throw Catalog.Refuse(
                layer,
                $"srid is {wanted}, but column {column} of {layer.Table} has SRID {srid}. srid only replaces SRID 0. Remove it"
            );
        }

        return _readable.Contains(srid)
            ? srid
            : throw Catalog.Refuse(
                layer,
                $"{layer.Table} has SRID {srid}. This version reads 3857 and 4326 only. Create a view with "
                    + $"ST_Transform({SqlName.Quote(column)}, 3857) and an index on the same expression, and use the view as table",
                ErrorKind.UnsupportedOperation,
                new SridException(srid)
            );
    }

    private static async Task CheckSpatialIndexAsync(
        Catalog catalog,
        TableInfo table,
        ImmutableArray<IndexInfo> indexes,
        ImmutableArray<string>.Builder warnings
    )
    {
        // The index of a view or a foreign table lies elsewhere and cannot be seen from here.
        if (
            table.Kind is TableKind.View or TableKind.Foreign
            || indexes.Any(i => i.IsSpatial && i.Columns.FirstOrDefault() == table.GeometryColumn.Name)
            || (
                table.Kind == TableKind.Partitioned
                && await catalog.AllPartitionsHaveSpatialIndexAsync(table).ConfigureAwait(false)
            )
        )
        {
            return;
        }

        warnings.Add(
            $"{InspectionWarnings.NoSpatialIndex}{table.QuotedName}: every map reads the whole table. "
                + $"Run CREATE INDEX ON {table.QuotedName} USING gist ({SqlName.Quote(table.GeometryColumn.Name)})."
        );
    }

    private static (ImmutableArray<string> Key, bool Unique) FindKey(
        LayerDefinition layer,
        TableInfo table,
        ImmutableArray<IndexInfo> indexes,
        ImmutableArray<string>.Builder warnings
    )
    {
        // The index of a parent covers none of the rows of its children, which a query reads as well. A partition
        // can have a unique index only together with its parent.
        var mayRepeat = table.HasChildren && table.Kind == TableKind.Table;
        if (!layer.Key.IsDefaultOrEmpty)
        {
            foreach (var name in layer.Key)
            {
                if (table.Find(name) is not { Class: not (ColumnClass.Geometry or ColumnClass.Geography) })
                {
                    throw Catalog.Refuse(
                        layer,
                        $"table {table.Schema}.{table.Name} has no column {name} that can be a key. Change key"
                    );
                }
            }

            return (layer.Key, !mayRepeat && indexes.Any(i => i.IsUnique && i.Columns.All(layer.Key.Contains)));
        }

        var chosen = indexes.FirstOrDefault(i => i.IsUnique && i.Columns.Length > 0);
        if (chosen is not null)
        {
            return (chosen.Columns, !mayRepeat);
        }

        if (layer.Services.HasFlag(LayerServices.Wfs))
        {
            warnings.Add(
                $"{InspectionWarnings.NoKey}{table.QuotedName}: WFS does not offer this layer. Name one with key, or "
                    + "create a primary key."
            );
        }

        return ([], false);
    }

    /// <summary>Null with a warning: nobody knows it. An area that nobody measured must not look like an extent.</summary>
    private async Task<Box?> FindExtentAsync(
        Catalog catalog,
        TableInfo table,
        Crs crs,
        long rows,
        ImmutableArray<string>.Builder warnings
    )
    {
        // PostGIS takes the estimate from a GiST index if the table has one. The index of a partitioned table has no
        // file, so the statement can fail, and the driver closes the connection after it. There the estimate is last.
        // After an estimate that failed, nothing is asked.
        Box? found;
        if (table.Kind == TableKind.Partitioned)
        {
            found = await ExactAsync(catalog, table, rows).ConfigureAwait(false)
                ?? (await EstimateAsync(catalog, table, crs).ConfigureAwait(false)).Box;
        }
        else
        {
            var (estimate, failed) = await EstimateAsync(catalog, table, crs).ConfigureAwait(false);
            found = estimate ?? (failed ? null : await ExactAsync(catalog, table, rows).ConfigureAwait(false));
        }

        if (found is { } box && IsFinite(box))
        {
            return box;
        }

        warnings.Add(
            $"The extent of {table.Schema}.{table.Name} is not known, so WMS announces the area of use of {crs.Id} and "
                + "WFS no box. Set extent for this layer."
        );
        return null;
    }

    /// <summary>
    /// Null for a table with too many rows, without geometries, or too slow to read, and once an error closed the
    /// connection.
    /// </summary>
    private async Task<Box?> ExactAsync(Catalog catalog, TableInfo table, long rows)
    {
        if (rows < 0 || rows > limits.ExactExtentRows || !catalog.IsOpen)
        {
            return null;
        }

        try
        {
            return await catalog.ExactExtentAsync(table).ConfigureAwait(false);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            // A view can be slow in spite of few rows. The warning about the extent says what to do.
            return null;
        }
    }

    /// <summary>
    /// Null without statistics, and for a column whose type is a domain over geometry: PostGIS 3.7 refuses it with
    /// XX000. Failed: PostGIS raised an error, such as for the missing file of a partitioned table's index. The driver
    /// closes the connection after such an error, so nothing more can be asked.
    /// </summary>
    private static async Task<(Box? Box, bool Failed)> EstimateAsync(Catalog catalog, TableInfo table, Crs crs)
    {
        if (table.Kind is TableKind.View or TableKind.Foreign || table.CountedRows < 0 || table.GeometryColumn.IsDomain)
        {
            return (null, false);
        }

        try
        {
            return (Widen(await catalog.EstimatedExtentAsync(table).ConfigureAwait(false), crs.AreaOfUse), false);
        }
        catch (PostgresException error)
            when (error.SqlState is PostgresErrorCodes.UndefinedFile or PostgresErrorCodes.InternalError)
        {
            return (null, true);
        }
    }

    /// <summary>Statistics come from a sample and miss the outermost features: 5% of the size are added on each side, but not beyond the world.</summary>
    private static Box? Widen(Box? estimated, Box area)
    {
        if (estimated is not { } box || !IsFinite(box))
        {
            return null;
        }

        double x = (box.MaxX - box.MinX) * 0.05,
            y = (box.MaxY - box.MinY) * 0.05;
        return new Box(
            Math.Min(box.MinX, Math.Max(box.MinX - x, area.MinX)),
            Math.Min(box.MinY, Math.Max(box.MinY - y, area.MinY)),
            Math.Max(box.MaxX, Math.Min(box.MaxX + x, area.MaxX)),
            Math.Max(box.MaxY, Math.Min(box.MaxY + y, area.MaxY))
        );
    }

    private static bool IsFinite(Box box) =>
        double.IsFinite(box.MinX)
        && double.IsFinite(box.MinY)
        && double.IsFinite(box.MaxX)
        && double.IsFinite(box.MaxY);
}
