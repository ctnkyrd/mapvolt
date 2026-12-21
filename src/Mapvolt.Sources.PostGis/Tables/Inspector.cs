using System.Collections.Immutable;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Queries;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tables;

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
        var forWfs = layer.Services.HasFlag(LayerServices.Wfs);
        if (forWfs && !key.IsEmpty && !await catalog.HasOrderAsync(table, key).ConfigureAwait(false))
        {
            warnings.Add(
                $"Key ({string.Join(", ", key)}) of {table.Schema}.{table.Name} has a column whose type has no order, "
                    + "such as json, xml or point, so the layer cannot be offered over WFS. Name another key."
            );
            (key, unique) = ([], false);
            CheckRights(layer, table, key, unreadable); // a map then reads the place of each row
        }
        else if (!unique && !key.IsEmpty)
        {
            warnings.Add(
                $"No unique index shows that key ({string.Join(", ", key)}) is unique and never NULL"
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
                $"Table {table.Schema}.{table.Name} has no statistics, so row counts are guesses. Run ANALYZE {table.QuotedName}."
            );
        }

        if (table.GeometryColumn.Geometry!.IsSurface)
        {
            warnings.Add(
                $"Column {table.GeometryColumn.Name} holds {table.GeometryColumn.Geometry.Name} surfaces, which are not drawn."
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
                    $"Layer {layer.Name}: the server may not read column {hidden.Name}, so WFS does not publish it. "
                        + "Grant SELECT on it, or list the wanted columns in `properties`."
                );
            }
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
    /// null when there is none. <paramref name="roles"/> is the list of the query, up to six names. Not written yet.
    /// </summary>
    internal static string? SchemaWritersWarning(
        string layer,
        string schema,
        bool everyRole,
        IReadOnlyList<string>? roles
    ) => throw new NotImplementedException();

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
                    + $"the connection SELECT on {table.QuotedName}"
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
                    $"column {column} of {layer.Table} has SRID 0, so its place on the earth is unknown. Set srid for this layer"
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
                ErrorKind.UnsupportedOperation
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
            $"Table {table.Schema}.{table.Name} has no spatial index, so every map reads the whole table. "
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

        warnings.Add(
            $"{table.Schema}.{table.Name} has no key, so it cannot be offered over WFS. "
                + "Name one with key, or create a primary key."
        );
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
        var found =
            table.Kind == TableKind.Partitioned
                ? await ExactAsync(catalog, table, rows).ConfigureAwait(false)
                    ?? await EstimateOfPartitionedAsync(catalog, table, crs).ConfigureAwait(false)
                : await EstimateAsync(catalog, table, crs).ConfigureAwait(false)
                    ?? await ExactAsync(catalog, table, rows).ConfigureAwait(false);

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

    /// <summary>Null for a table with too many rows, without geometries, or too slow to read.</summary>
    private async Task<Box?> ExactAsync(Catalog catalog, TableInfo table, long rows)
    {
        if (rows < 0 || rows > limits.ExactExtentRows)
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

    /// <summary>Null without statistics.</summary>
    private static async Task<Box?> EstimateAsync(Catalog catalog, TableInfo table, Crs crs) =>
        table.Kind is not (TableKind.View or TableKind.Foreign) && table.CountedRows >= 0
            ? Widen(await catalog.EstimatedExtentAsync(table).ConfigureAwait(false), crs.AreaOfUse)
            : null;

    /// <summary>Null also if PostGIS looked for the file of the parent's index. Then the connection is closed.</summary>
    private static async Task<Box?> EstimateOfPartitionedAsync(Catalog catalog, TableInfo table, Crs crs)
    {
        try
        {
            return await EstimateAsync(catalog, table, crs).ConfigureAwait(false);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UndefinedFile)
        {
            return null;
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
