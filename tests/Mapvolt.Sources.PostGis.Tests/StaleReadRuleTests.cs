using System.Collections.Immutable;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tables;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// When a refused read names its layer as stale, without a database: the translation of the driver's error, the latch
/// that stops a second 42883 once an inspection found the table unchanged, and what counts as the same description of
/// a table.
/// </summary>
public sealed class StaleReadRuleTests : IAsyncDisposable
{
    private readonly Database _database = new(
        new SourceDefinition("city", "env:CITY_DB", GeometryEncoding.Twkb, 1.1),
        _ => "Host=db.invalid;Username=reader",
        new PostGisLimits()
    );

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    private static PostgresException Refusal(string sqlState, int position = 15) =>
        new("refused", "ERROR", "ERROR", sqlState, position: position);

    // ---- the translation ----

    public static TheoryData<string, QueryPurpose> StaleCodes =>
        new()
        {
            { "42P01", QueryPurpose.Map },
            { "42P01", QueryPurpose.Features },
            { "42P01", QueryPurpose.Count },
            { "42703", QueryPurpose.Map },
            { "42703", QueryPurpose.Features },
            { "42703", QueryPurpose.Count },
            { "42883", QueryPurpose.Map },
            { "42883", QueryPurpose.Features },
            { "42883", QueryPurpose.Count },
        };

    [Theory]
    [MemberData(nameof(StaleCodes))]
    public void A_read_refused_at_a_name_in_its_statement_names_the_layer(string sqlState, QueryPurpose purpose)
    {
        var cause = Refusal(sqlState);

        var error = _database.Translate(cause, "parcels", purpose, layerIsKnown: true);

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal(
            "Source city, layer parcels: the table has changed since the configuration was loaded. "
                + "Ask the operator to check it.",
            error.Message
        );
        Assert.Same(cause, error.InnerException);
        Assert.Equal("parcels", error.StaleLayer);
    }

    [Theory]
    [InlineData("42P01")]
    [InlineData("42703")]
    [InlineData("42883")]
    public void An_inspection_never_names_the_layer(string sqlState) =>
        Assert.Null(_database.Translate(Refusal(sqlState), "parcels", purpose: null, layerIsKnown: true).StaleLayer);

    [Theory]
    [InlineData("42P01")]
    [InlineData("42703")]
    [InlineData("42883")]
    public void A_read_that_cannot_tell_which_statement_was_refused_does_not_name_the_layer(string sqlState)
    {
        var error = _database.Translate(Refusal(sqlState), "parcels", QueryPurpose.Map, layerIsKnown: false);

        Assert.Null(error.StaleLayer);
        Assert.StartsWith("Source city, layer parcels: the table has changed", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("42P01")]
    [InlineData("42703")]
    [InlineData("42883")]
    public void An_error_raised_inside_a_function_has_no_position_and_does_not_name_the_layer(string sqlState)
    {
        var error = _database.Translate(Refusal(sqlState, position: 0), "parcels", QueryPurpose.Map, true);

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Null(error.StaleLayer);
    }

    [Fact]
    public void The_callers_of_today_name_no_layer() =>
        Assert.Null(_database.Translate(Refusal("42703"), "parcels", QueryPurpose.Map).StaleLayer);

    [Theory]
    [InlineData("42501")] // no right to read
    [InlineData("57014")] // out of time
    [InlineData("54000")] // a row too large
    [InlineData("42704")] // an object that does not exist, such as a type
    public void Other_errors_of_the_database_never_name_the_layer(string sqlState)
    {
        var error = _database.Translate(Refusal(sqlState), "parcels", QueryPurpose.Map, layerIsKnown: true);

        Assert.Null(error.StaleLayer);
    }

    [Fact]
    public void An_error_of_the_network_never_names_the_layer() =>
        Assert.Null(
            _database.Translate(new IOException("reset"), "parcels", QueryPurpose.Map, layerIsKnown: true).StaleLayer
        );

    // ---- the latch ----

    private static readonly (string Table, string? Geometry) _key = ("osm.roads", null);

    private static ColumnInfo Column(string name, ColumnClass type = ColumnClass.Text) =>
        new(name, type, AttributeType.Text, "text", false, null);

    private static readonly ColumnInfo _geometry = new(
        "geom",
        ColumnClass.Geometry,
        AttributeType.Bytes,
        "geometry",
        false,
        new GeometryType("POINT", 4326, false)
    );

    /// <summary>A new array and new records each time, as a fresh read of the catalog gives them.</summary>
    private static TableInfo Table(ColumnClass kind = ColumnClass.Text, double rows = 10) =>
        new(
            16384,
            "osm",
            "roads",
            TableKind.Table,
            false,
            rows,
            [
                Column("id", ColumnClass.Integer) with
                {
                    Attribute = AttributeType.Int32,
                    TypeName = "int4",
                },
                Column("kind", kind),
                _geometry with
                { },
            ],
            _geometry with
            { }
        );

    [Fact]
    public void A_second_refusal_after_an_inspection_that_found_the_table_unchanged_is_not_reported()
    {
        var latch = new StaleReads();
        var reported = Table();
        var inspectedAgain = Table();
        var retyped = Table(ColumnClass.TextByCast);

        Assert.True(latch.MayReport(_key, reported));
        Assert.True(latch.MayReport(_key, reported)); // no inspection yet: every read before the round is stale
        Assert.False(latch.MayReport(_key, inspectedAgain));
        Assert.True(latch.MayReport(_key, retyped));
        latch.Read(_key);
        Assert.True(latch.MayReport(_key, inspectedAgain));
    }

    [Fact]
    public void A_read_that_ends_without_error_opens_the_latch_again()
    {
        var latch = new StaleReads();
        var inspectedAgain = Table();
        Assert.True(latch.MayReport(_key, Table()));
        Assert.False(latch.MayReport(_key, inspectedAgain));

        latch.Read(_key);

        Assert.True(latch.MayReport(_key, inspectedAgain));
    }

    /// <summary>A clock that stands still until the test sets it.</summary>
    private sealed class StillClock : TimeProvider
    {
        public TimeSpan Now { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now.Ticks;
    }

    [Fact]
    public void The_latch_holds_for_60_s()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), StaleReads.Holds);
    }

    /// <summary>After 60 s a 42883 is reported again, so a type that changed back and forth costs one more round.</summary>
    [Fact]
    public void The_latch_holds_for_60_s_from_the_report_it_answers()
    {
        var clock = new StillClock();
        var latch = new StaleReads(clock);
        var reported = Table();
        var inspectedAgain = Table();
        var inspectedOnceMore = Table();

        Assert.True(latch.MayReport(_key, reported));
        clock.Now = TimeSpan.FromMilliseconds(59_999);
        Assert.False(latch.MayReport(_key, inspectedAgain));
        clock.Now = TimeSpan.FromSeconds(60);
        Assert.True(latch.MayReport(_key, inspectedAgain));
        Assert.False(latch.MayReport(_key, inspectedOnceMore));
        Assert.True(latch.MayReport(_key, inspectedAgain)); // the one reported last: no inspection since
    }

    [Fact]
    public void A_table_the_source_does_not_know_is_always_reported()
    {
        var latch = new StaleReads();
        Assert.True(latch.MayReport(_key, Table()));

        Assert.True(latch.MayReport(_key, null));
        Assert.True(latch.MayReport(_key, null));
    }

    [Fact]
    public void Each_table_and_geometry_column_has_its_own_latch()
    {
        var latch = new StaleReads();
        Assert.True(latch.MayReport(_key, Table()));

        Assert.True(latch.MayReport(("osm.roads", "centre"), Table()));
        Assert.True(latch.MayReport(("osm.rails", null), Table()));
    }

    // ---- the same description ----

    [Fact]
    public void Two_reads_of_an_unchanged_catalog_give_the_same_description_whatever_the_rows()
    {
        Assert.True(Table().SameDescription(Table()));
        Assert.True(Table(rows: 10).SameDescription(Table(rows: 2_000_000)));
    }

    public static TheoryData<string> Changes => [.. _changes.Keys];

    private static readonly Dictionary<string, Func<TableInfo, TableInfo>> _changes = new()
    {
        ["oid"] = t => t with { Oid = 16385 },
        ["schema"] = t => t with { Schema = "osm2" },
        ["name"] = t => t with { Name = "roads2" },
        ["kind of table"] = t => t with { Kind = TableKind.View },
        ["children"] = t => t with { HasChildren = true },
        ["class of a column"] = t =>
            t with
            {
                Columns = t.Columns.SetItem(1, t.Columns[1] with { Class = ColumnClass.TextByCast }),
            },
        ["type name of a column"] = t =>
            t with
            {
                Columns = t.Columns.SetItem(1, t.Columns[1] with { TypeName = "varchar" }),
            },
        ["attribute type of a column"] = t =>
            t with
            {
                Columns = t.Columns.SetItem(1, t.Columns[1] with { Attribute = AttributeType.Json }),
            },
        ["not null of a column"] = t => t with { Columns = t.Columns.SetItem(1, t.Columns[1] with { NotNull = true }) },
        ["collation of a column"] = t =>
            t with
            {
                Columns = t.Columns.SetItem(1, t.Columns[1] with { IsNondeterministic = true }),
            },
        ["name of a column"] = t => t with { Columns = t.Columns.SetItem(1, t.Columns[1] with { Name = "sort" }) },
        ["order of the columns"] = t => t with { Columns = [t.Columns[1], t.Columns[0], t.Columns[2]] },
        ["a column more"] = t => t with { Columns = t.Columns.Add(Column("note")) },
        ["a column less"] = t => t with { Columns = t.Columns.RemoveAt(1) },
        ["srid of the geometry"] = t =>
            t with
            {
                GeometryColumn = t.GeometryColumn with { Geometry = new GeometryType("POINT", 3857, false) },
            },
        ["name of the geometry"] = t => t with { GeometryColumn = t.GeometryColumn with { Name = "centre" } },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public void Any_other_change_gives_another_description(string change)
    {
        var changed = _changes[change](Table());

        Assert.False(Table().SameDescription(changed));
        Assert.False(changed.SameDescription(Table()));
    }
}
