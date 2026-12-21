using System.Collections.Immutable;
using Mapvolt.Core;
using Mapvolt.Projection;
using Mapvolt.Sources.PostGis.Queries;
using Mapvolt.Sources.PostGis.Tables;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>The statements for pages of features and for their number, compared with the files in <c>sql/</c>.</summary>
public sealed class FeatureSqlTests
{
    private static readonly Box _box = new(3225000, 5010000, 3230000, 5012500);
    private static readonly RowFilter _open = new Compare("tunnel", CompareOperator.Equal, false);
    private static readonly RowFilter _wide = new AllOf([
        new Compare("lanes", CompareOperator.GreaterOrEqual, 2L),
        new Compare("lanes", CompareOperator.Less, 5L),
    ]);

    private static TableInfo Table(string geometry = "LINESTRING", bool mayHaveZ = false, int srid = 3857)
    {
        ColumnInfo Column(string name, ColumnClass columnClass, AttributeType attribute, string type) =>
            new(name, columnClass, attribute, type, true, null);
        var type = new GeometryType(geometry, srid, mayHaveZ) { Schema = "postgis" };
        var geom = new ColumnInfo("geom", ColumnClass.Geometry, AttributeType.Bytes, "geometry", false, type);
        ImmutableArray<ColumnInfo> columns =
        [
            Column("id", ColumnClass.Integer, AttributeType.Int64, "int8"),
            Column("class", ColumnClass.Text, AttributeType.Text, "text"),
            Column("lanes", ColumnClass.Integer, AttributeType.Int32, "int4"),
            Column("width", ColumnClass.Real, AttributeType.Double, "float4"),
            Column("length", ColumnClass.Double, AttributeType.Double, "float8"),
            Column("cost", ColumnClass.Decimal, AttributeType.Decimal, "numeric"),
            Column("tunnel", ColumnClass.Boolean, AttributeType.Boolean, "bool"),
            Column("state", ColumnClass.TextByCast, AttributeType.Text, "road_state") with
            {
                InCatalog = false,
            },
            Column("built", ColumnClass.Date, AttributeType.Date, "date"),
            Column("opens", ColumnClass.Time, AttributeType.Time, "time"),
            Column("counted", ColumnClass.Timestamp, AttributeType.LocalDateTime, "timestamp"),
            Column("valid to", ColumnClass.TimestampWithZone, AttributeType.Instant, "timestamptz"),
            Column("rest", ColumnClass.Other, AttributeType.Duration, "interval"),
            Column("photo", ColumnClass.Other, AttributeType.Bytes, "bytea"),
            Column("more", ColumnClass.Other, AttributeType.Json, "jsonb"),
            Column("code", ColumnClass.Uuid, AttributeType.Text, "uuid"),
            Column("a \"b\"", ColumnClass.Other, AttributeType.Text, "_int4"),
            geom,
        ];
        return new TableInfo(1, "osm", "roads", TableKind.Table, false, 5000, columns, geom);
    }

    private static string Sql(
        QueryPurpose purpose,
        string[]? columns = null,
        string[]? key = null,
        RowFilter? filter = null,
        RowFilter? asked = null,
        Box? box = null,
        TableInfo? table = null
    )
    {
        var crs = new ClosedFormProjection().Resolve("EPSG:3857");
        var facts = new LayerFacts(crs, null, [.. key ?? ["id"]], true, 5000, null, null, [], []);
        var layer = Layers.Layer("osm.roads", filter: filter);
        var query =
            purpose == QueryPurpose.Count
                ? Features.Count(layer, facts, box, asked)
                : Features.Page(layer, facts, columns ?? [], 1000, 2000, box, asked);
        // The source reads with TWKB for maps. Features need every digit, so they never do.
        var built = MapQuery.Build(query, table ?? Table(), GeometryEncoding.Twkb)!;
        return $"{built.Sql}\n\n{SqlTests.ValuesOf(built.Values)}".TrimEnd('\n');
    }

    private static readonly Dictionary<string, Func<string>> _forms = new()
    {
        ["features-page"] = () => Sql(QueryPurpose.Features, ["id", "class", "lanes"], box: _box),
        ["features-no-condition"] = () => Sql(QueryPurpose.Features, ["class"]),
        ["features-filters"] = () => Sql(QueryPurpose.Features, ["class"], filter: _open, asked: _wide, box: _box),
        ["features-types"] = () => Sql(QueryPurpose.Features, [.. Table().Columns.SkipLast(1).Select(c => c.Name)]),
        ["features-two-keys"] = () => Sql(QueryPurpose.Features, ["valid to"], key: ["id", "valid to"]),
        ["features-any-type"] = () => Sql(QueryPurpose.Features, ["class"], table: Table("GEOMETRY", true)),
        ["count-no-condition"] = () => Sql(QueryPurpose.Count),
        ["count-filters"] = () => Sql(QueryPurpose.Count, filter: _open, asked: _wide, box: _box),
        ["count-or"] = () => Sql(QueryPurpose.Count, asked: new Or([Is("class", "motorway"), new IsNull("lanes")])),
        ["count-or-empty"] = () => Sql(QueryPurpose.Count, asked: new Or([])),
        ["count-not"] = () => Sql(QueryPurpose.Count, asked: new Not(Is("lanes", 2L))),
        ["count-like"] = () =>
            Sql(
                QueryPurpose.Count,
                asked: new AllOf([
                    new Like("class", "a\\_b%'; DROP TABLE roads; --", MatchCase: true),
                    new Like("state", "op_n", MatchCase: false),
                    new Like("code", "a0ee%", MatchCase: true),
                ])
            ),
        ["count-in-box"] = () => Sql(QueryPurpose.Count, asked: new InBox(_box)),
        ["features-box-no-srid"] = () =>
            Sql(
                QueryPurpose.Features,
                asked: new Not(new InBox(new Box(1, 2, 3, 4))),
                box: _box,
                table: Table(srid: 0)
            ),
        ["features-nested"] = () =>
            Sql(
                QueryPurpose.Features,
                filter: _open,
                asked: new Or([
                    new Like("class", "%way", MatchCase: false),
                    new Not(new IsNull("lanes")),
                    new InBox(_box),
                    new AllOf([new AnyOf("lanes", [1L, 2L]), new Not(new Or([Is("class", "path"), new Or([])]))]),
                ])
            ),
    };

    private static Compare Is(string column, object value) => new(column, CompareOperator.Equal, value);

    public static readonly TheoryData<string> Names = [.. _forms.Keys];

    [Theory]
    [MemberData(nameof(Names))]
    public void Sql_is_as_stored(string name) => SqlTests.AssertIsStored(name, _forms[name]());

    /// <summary>
    /// With an infinite corner PostGIS misses the points inside without a word, and a NaN is an error of the database. So
    /// such a box never gets as far as a statement.
    /// </summary>
    [Theory]
    [InlineData(double.NaN, 0, 1, 1)]
    [InlineData(0, double.NegativeInfinity, 1, 1)]
    [InlineData(0, 0, double.PositiveInfinity, 1)]
    [InlineData(0, 0, 1, double.NaN)]
    public void A_box_that_is_not_finite_is_refused_before_the_database(double x1, double y1, double x2, double y2)
    {
        var box = new Box(x1, y1, x2, y2);
        foreach (var purpose in new[] { QueryPurpose.Features, QueryPurpose.Count })
        {
            AssertRefused(() => Sql(purpose, box: box));
            AssertRefused(() => Sql(purpose, asked: new InBox(box)));
            AssertRefused(() => Sql(purpose, asked: new Not(new Or([new InBox(_box), new InBox(box)]))));
        }
    }

    /// <summary>The reader of a filter allows 32 levels. One that is far deeper must not end the process.</summary>
    [Fact]
    public void Nesting_has_a_limit_for_every_kind_of_condition()
    {
        foreach (
            var around in new Func<RowFilter, RowFilter>[] { f => new Not(f), f => new Or([f]), f => new AllOf([f]) }
        )
        {
            RowFilter Nested(int levels) =>
                Enumerable.Range(0, levels).Aggregate(Is("lanes", 2L), (RowFilter f, int _) => around(f));

            Assert.Contains(
                "\"lanes\" OPERATOR(pg_catalog.=) $1",
                Sql(QueryPurpose.Count, asked: Nested(32)),
                StringComparison.Ordinal
            );
            AssertRefused(() => Sql(QueryPurpose.Count, asked: Nested(33)));
            AssertRefused(() => Sql(QueryPurpose.Count, asked: Nested(100_000)));
        }
    }

    private static void AssertRefused(Func<string> build) =>
        Assert.Equal(ErrorKind.InvalidParameter, Assert.Throws<MapvoltException>(build).Kind);
}
