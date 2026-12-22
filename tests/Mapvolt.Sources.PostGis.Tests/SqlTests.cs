using System.Collections.Immutable;
using System.Globalization;
using Mapvolt.Core;
using Mapvolt.Projection;
using Mapvolt.Sources.PostGis.Queries;
using Mapvolt.Sources.PostGis.Tables;
using Npgsql;
using NpgsqlTypes;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Every form of SQL that the reader generates, compared with the files in <c>sql/</c>. A new form needs a new
/// file, and a changed file is a change that somebody reads. No database is needed.
/// </summary>
public sealed class SqlTests
{
    private static readonly Box _box = new(3225000, 5010000, 3230000, 5012500);
    private static readonly RowFilter _motorway = new Compare("class", CompareOperator.Equal, "motorway");
    private static readonly RowFilter _main = new AnyOf("class", ["primary", "secondary"]);
    private static readonly RowFilter _noClass = new IsNull("class");
    private static readonly RowFilter _wide = new AllOf([
        new Compare("lanes", CompareOperator.GreaterOrEqual, 2L),
        new Compare("lanes", CompareOperator.Less, 5L),
        new Compare("width", CompareOperator.NotEqual, 0.1),
    ]);

    private static TableInfo Table(
        TableKind kind = TableKind.Table,
        string geometry = "LINESTRING",
        bool mayHaveZ = false,
        bool hasChildren = false,
        string postgis = "postgis",
        bool enumState = false
    )
    {
        ColumnInfo Column(string name, ColumnClass columnClass, string type) =>
            new(name, columnClass, AttributeType.Text, type, true, null);
        var geom = new ColumnInfo(
            "geom",
            ColumnClass.Geometry,
            AttributeType.Bytes,
            "geometry",
            false,
            new GeometryType(geometry, 3857, mayHaveZ) { Schema = postgis }
        );
        ImmutableArray<ColumnInfo> columns =
        [
            Column("id", ColumnClass.Integer, "int8"),
            Column("class", ColumnClass.Text, "text"),
            Column("lanes", ColumnClass.Integer, "int4"),
            Column("width", ColumnClass.Real, "float4"),
            Column("tunnel", ColumnClass.Boolean, "bool"),
            Column("built", ColumnClass.Date, "date"),
            enumState
                ? Column("state", ColumnClass.TextByCast, "road_state") with
                {
                    InCatalog = false,
                    IsEnum = true,
                }
                : Column("state", ColumnClass.TextByCast, "road_state") with
                {
                    InCatalog = false,
                },
            Column("a \"b\"", ColumnClass.Text, "text"),
            geom,
        ];
        return new TableInfo(1, "osm", "roads", kind, hasChildren, 5000, columns, geom);
    }

    private static string Map(
        TableInfo table,
        string[]? key = null,
        CompiledStyle? style = null,
        RowFilter[]? conditions = null,
        RowFilter? filter = null,
        GeometryEncoding transfer = GeometryEncoding.Twkb,
        double tolerance = 0.05,
        bool withBox = true
    )
    {
        var facts = new LayerFacts(
            new ClosedFormProjection().Resolve("EPSG:3857"),
            null,
            [.. key ?? ["id"]],
            true,
            5000,
            null,
            null,
            [],
            []
        );
        var query = Layers.Query(
            Layers.Layer("osm.roads", filter: filter),
            facts,
            withBox ? _box : null,
            tolerance,
            conditions,
            style
        );
        var built = MapQuery.Build(query, table, transfer)!;
        return $"{built.Sql}\n\n{ValuesOf(built.Values)}\n-- sort key: {built.SortKey}";
    }

    /// <summary>One line of comment for each value of a statement.</summary>
    internal static string ValuesOf(IReadOnlyList<NpgsqlParameter> found)
    {
        static string Text(object? value) =>
            value is DateOnly date
                ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        var values = found.Select(
            (value, i) =>
                value.Value is Array list
                    ? $"-- ${i + 1} {value.NpgsqlDbType & ~NpgsqlDbType.Array}[]: {string.Join(", ", list.Cast<object>().Select(Text))}"
                    : $"-- ${i + 1} {value.NpgsqlDbType}: {Text(value.Value)}"
        );
        return string.Join('\n', values);
    }

    public static readonly TheoryData<string> Names = [.. All().Select(form => form.Name)];

    /// <summary>The text of a form is made only when its test runs, so a form that cannot be built fails alone.</summary>
    private static IEnumerable<(string Name, Func<string> Sql)> All()
    {
        yield return ("map-no-condition", () => Map(Table()));
        yield return ("map-no-box", () => Map(Table(), withBox: false));
        yield return ("map-rules-with-rest", () =>
            Map(
                Table(),
                conditions: [_motorway, _main, new Compare("class", CompareOperator.Equal, "footway")],
                style: Layers.Style(Layers.Rule(0), Layers.Rule(1), Layers.Rule(2, to: 500), Layers.Rule()),
                filter: new Compare("tunnel", CompareOperator.Equal, false)
            )
        );
        yield return ("map-rules-without-rest", () =>
            Map(Table(), conditions: [_motorway, _wide, _noClass], style: Layers.Style(Layers.Rule(1), Layers.Rule(2)))
        );
        yield return ("map-filter-types", () =>
            Map(
                Table(),
                filter: new AllOf([
                    _wide,
                    new Compare("built", CompareOperator.LessOrEqual, "2026-12-31"),
                    new Compare("state", CompareOperator.Equal, "open"),
                    new Compare("a \"b\"", CompareOperator.Greater, "'; DROP TABLE roads; --"),
                    new AnyOf("lanes", [1L, 2L]),
                ])
            )
        );
        yield return ("map-wkb", () => Map(Table(), transfer: GeometryEncoding.Wkb));
        yield return ("map-wkb-more-than-7-digits", () => Map(Table(), tolerance: 1e-9));
        yield return ("map-z", () => Map(Table(mayHaveZ: true)));
        yield return ("map-any-type", () => Map(Table(geometry: "GEOMETRY")));
        yield return ("map-any-type-z", () =>
            Map(Table(geometry: "GEOMETRY", mayHaveZ: true), transfer: GeometryEncoding.Wkb)
        );
        yield return ("map-key-text", () => Map(Table(), key: ["class"]));
        yield return ("map-key-other-type", () => Map(Table(), key: ["built"]));
        yield return ("map-key-two-columns", () => Map(Table(), key: ["class", "lanes"]));
        yield return ("map-key-enum", () => Map(Table(enumState: true), key: ["state"]));
        yield return ("map-no-key-table", () => Map(Table(), key: []));
        yield return ("map-no-key-partitions", () => Map(Table(TableKind.Partitioned, hasChildren: true), key: []));
        yield return ("map-no-key-view", () => Map(Table(TableKind.View), key: []));
        yield return ("map-postgis-schema-quoted", () => Map(Table(postgis: "Post \"GIS\"")));

        yield return ("catalog-table", () => CatalogSql.Table);
        yield return ("catalog-columns", () => CatalogSql.Columns);
        yield return ("catalog-indexes", () => CatalogSql.Indexes);
        yield return ("catalog-partition-indexes", () => CatalogSql.PartitionsWithSpatialIndex);
        yield return ("catalog-key-without-null", () => CatalogSql.HasNull(Table(), ["id", "class"]));
        yield return ("catalog-key-order", () => CatalogSql.KeyOrder(Table(), ["id", "class"]));
        yield return ("catalog-rows", () => CatalogSql.EstimateRows(Table()));
        yield return ("catalog-srids", () => CatalogSql.SampleSrids(Table()));
        yield return ("catalog-srid-authority", () => CatalogSql.SridAuthority(Table()));
        yield return ("catalog-unreadable-columns", () => CatalogSql.UnreadableColumns);
        yield return ("connection-settings", () => Database.SettingsCheck);
        yield return ("catalog-extent-estimated", () => string.Join(";\n", CatalogSql.EstimatedExtentBatch(Table())));
        yield return ("catalog-schema-writers", () => CatalogSql.SchemaWriters);
        yield return ("catalog-plan-columns", () =>
            CatalogSql.PlanColumns(Table(), ["id", "class", "state", "a \"b\""])
        );
        yield return ("catalog-extent-exact", () => CatalogSql.ExactExtent(Table()));
        yield return ("catalog-draft-columns", () => CatalogSql.DraftColumns);
        yield return ("catalog-draft-counts", () => CatalogSql.DraftCounts);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Sql_is_as_stored(string name) => AssertIsStored(name, All().Single(form => form.Name == name).Sql());

    internal static void AssertIsStored(string name, string sql)
    {
        var actual = sql + "\n";
        var file = Path.Combine(AppContext.BaseDirectory, "sql", name + ".sql");
        if (!File.Exists(file) || File.ReadAllText(file) != actual)
        {
            var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "sql-actual"));
            File.WriteAllText(Path.Combine(folder.FullName, name + ".sql"), actual);
        }

        Assert.True(File.Exists(file), $"sql/{name}.sql is missing. The text of this run is in sql-actual.");
        Assert.Equal(File.ReadAllText(file), actual);
    }

    [Fact]
    public void Every_stored_file_belongs_to_a_form()
    {
        var files = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "sql"), "*.sql");

        Assert.Equal(
            All().Select(form => form.Name).Concat(FeatureSqlTests.Names.Select(row => row.Data)).Order(),
            files.Select(f => Path.GetFileNameWithoutExtension(f)).Order()
        );
    }

    /// <summary>Half a unit of the last digit, and for negative digits the 32 bit factor of PostGIS (see MapQuery).</summary>
    [Theory]
    [InlineData(0.05, 1)]
    [InlineData(0.049, 2)]
    [InlineData(0.5, 0)]
    [InlineData(5, 0)]
    [InlineData(5.5, -1)]
    [InlineData(7827, -4)]
    [InlineData(1e9, -7)]
    [InlineData(5e-8, 7)]
    [InlineData(4.9e-8, null)]
    [InlineData(0, null)]
    [InlineData(double.NaN, null)]
    public void Digits_keep_the_rounding_below_the_tolerance(double tolerance, int? digits) =>
        Assert.Equal(digits, MapQuery.Digits(tolerance, new ClosedFormProjection().Resolve("EPSG:3857").AreaOfUse));
}
