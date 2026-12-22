using System.Diagnostics;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Which tables a survey lists, in which order, and where it refuses. It never cuts a list.</summary>
public sealed class SurveyListingTests : IAsyncLifetime
{
    private const string Schema = Surveys.Schema;
    private const string Second = Surveys.Second;

    public ValueTask InitializeAsync() => Surveys.CreateAsync();

    public ValueTask DisposeAsync() => Surveys.DropAsync();

    /// <summary>
    /// A child of plain inheritance is a table of its own. A partition is none, on every level and in every schema.
    /// </summary>
    [Fact]
    public async Task Listing_finds_every_kind_of_table_and_leaves_out_partitions()
    {
        await Surveys.SqlAsync(
            $"""
            CREATE TABLE a_table (id serial PRIMARY KEY, geom geometry(LineString, 3857));
            CREATE INDEX ON a_table USING gist (geom);
            CREATE TABLE b_child (more text) INHERITS (a_table);
            CREATE TABLE c_parts (id int PRIMARY KEY, geom geometry(Point, 4326)) PARTITION BY LIST (id);
            CREATE TABLE c_parts_1 PARTITION OF c_parts FOR VALUES IN (1);
            CREATE TABLE {Second}.c_parts_2 PARTITION OF c_parts FOR VALUES IN (2, 3) PARTITION BY LIST (id);
            CREATE TABLE {Second}.c_parts_3 PARTITION OF {Second}.c_parts_2 FOR VALUES IN (3);
            CREATE VIEW d_view AS SELECT * FROM a_table;
            CREATE MATERIALIZED VIEW e_materialised AS SELECT * FROM a_table;
            CREATE FOREIGN TABLE f_foreign (geom geometry(Point, 3857)) SERVER reader_tests_files
              OPTIONS (program 'echo "SRID=3857;POINT(1 1)"');
            CREATE TABLE g_plain (id int) PARTITION BY LIST (id);
            CREATE TABLE {Second}.g_plain_1 PARTITION OF g_plain FOR VALUES IN (1);
            CREATE VIEW h_plain AS SELECT 1 AS id;
            CREATE TABLE i_dropped (id int, geom geometry); ALTER TABLE i_dropped DROP COLUMN geom;
            """
        );

        var survey = await Surveys.RunAsync();
        var second = await Surveys.RunAsync(new SurveyOptions(Second));

        Assert.Equal(
            [
                "a_table geom: 3857 Line key id",
                "b_child geom: 3857 Line",
                "c_parts geom: 4326 Point key id",
                "d_view geom: 3857 Line",
                "e_materialised geom: 3857 Line",
                "f_foreign geom: 3857 Point",
            ],
            Surveys.Lines(survey)
        );
        Assert.Equal((3, 0, 0), (survey.WithoutGeometry, second.Tables.Length, second.WithoutGeometry));
    }

    /// <summary>The other schemas of the database are surveyed too, so a table gets little time: only names count.</summary>
    [Fact]
    public async Task Without_a_schema_all_are_listed_but_those_of_the_system_and_of_sessions()
    {
        await Surveys.SqlAsync(
            $"CREATE TABLE b (geom geometry); CREATE TABLE a (geom geometry); CREATE TABLE {Second}.c (geom geometry);"
        );
        await using var session = await RawConnection.OpenAsync(null);
        await using var temporary = new NpgsqlCommand("CREATE TEMP TABLE survey_temporary (geom geometry)", session);
        await temporary.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

        var tables = (await Surveys.RunAsync(new SurveyOptions { TableTime = TimeSpan.FromSeconds(1) })).Tables;

        Assert.Equal(
            [$"{Second}.c", $"{Schema}.a", $"{Schema}.b"],
            tables.Where(t => t.Schema is Schema or Second).Select(t => $"{t.Schema}.{t.Name}")
        );
        Assert.DoesNotContain(tables, t => t.Schema.StartsWith("pg_", StringComparison.Ordinal));
    }

    /// <summary>PostGIS brings a table and views without a geometry column. They must not be in the number.</summary>
    [Fact]
    public async Task Listing_leaves_out_the_members_of_extensions()
    {
        var own = await ReaderDatabase.ListAsync<long>(
            """
            SELECT count(*) FROM pg_class WHERE relnamespace = 'public'::regnamespace AND NOT relispartition
              AND relkind IN ('r', 'p', 'v', 'm', 'f') AND relname NOT IN ('raster_columns', 'raster_overviews')
              AND relname NOT IN ('spatial_ref_sys', 'geometry_columns', 'geography_columns')
            """
        );

        var survey = await Surveys.RunAsync(new SurveyOptions("public"));

        Assert.Equal(own[0], survey.Tables.Length + survey.WithoutGeometry);
    }

    /// <summary>
    /// The order is that of PostgreSQL, by the bytes of the names. .NET has another one for the last two, and for
    /// capital letters when it follows a language. The first table is the last one to be ready.
    /// </summary>
    [Fact]
    public async Task Two_surveys_give_the_same_tables_in_the_same_order()
    {
        string[] names = ["Zebra", "a_b", "ab", "ğ", "İskele", "\uFF21", "\U0001F600"];
        var tables = names.Skip(1).Reverse().Select(name => $"CREATE TABLE \"{name}\" (geom geometry(Point, 3857));");
        await Surveys.SqlAsync(
            "CREATE VIEW \"Zebra\" AS SELECT 'SRID=3857;POINT(1 1)'::geometry(Point, 3857) AS geom WHERE pg_sleep(0.5) IS NOT NULL;"
                + string.Concat(tables)
        );
        using var proxy = new StallingProxy(TestDatabase.ConnectionString());

        for (var round = 0; round < 2; round++)
        {
            var survey = await Surveys.RunAsync(new SurveyOptions(Schema) { Parallel = 2 }, proxy.ConnectionString);
            Assert.Equal(names.Select(name => $"{name} geom: 3857 Point"), Surveys.Lines(survey));
        }

        Assert.InRange(proxy.Peak, 1, 2);
        await Surveys.AllClosedAsync(proxy);
    }

    /// <summary>Only tables with a geometry column count.</summary>
    [Fact]
    public async Task More_tables_than_the_limit_refuse_and_nothing_is_cut()
    {
        await Surveys.SqlAsync(
            "CREATE TABLE a (geom geometry); CREATE TABLE b (geom geometry); CREATE TABLE c (geom geometry); CREATE TABLE d (id int);"
        );

        var survey = await Surveys.RunAsync(new SurveyOptions(Schema) { MostTables = 3 });

        Assert.Equal((3, 1), (survey.Tables.Length, survey.WithoutGeometry));
        await Surveys.StopsAsync(
            SurveyStop.TooManyTables,
            Surveys.RunAsync(new SurveyOptions(Schema) { MostTables = 2 })
        );
    }

    /// <summary>The listing takes 20,000 columns. With one more, a table at the end could be missing.</summary>
    [Fact]
    public async Task More_columns_than_the_listing_takes_refuse_as_well()
    {
        await Surveys.SqlAsync(
            """
            DO $$ BEGIN FOR v IN 1..13 LOOP
              EXECUTE (SELECT 'CREATE VIEW v' || v || ' AS SELECT ' || string_agg('NULL::public.geometry(Point, 3857) AS g' || i, ', ')
                       FROM generate_series(1, CASE v WHEN 13 THEN 800 ELSE 1600 END) i);
            END LOOP; END $$;
            """
        );
        Assert.Equal(13, (await Surveys.RunAsync()).Tables.Length);

        await Surveys.SqlAsync("CREATE TABLE one_more (geom geometry(Point, 3857))");

        await Surveys.StopsAsync(SurveyStop.TooManyColumns, Surveys.RunAsync());
    }

    /// <summary>Counted in the driver's own trace. Each table costs the same, and what is left over is the listing.</summary>
    [Fact]
    public async Task A_thousand_tables_need_two_listing_statements()
    {
        var statements = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                // The check of a new connection does not ask the catalogs, and it has no transaction.
                var asks = activity.TagObjects.Any(t => t.Value is string text && text.Contains("BEGIN READ ONLY"));
                Interlocked.Add(ref statements, asks ? 1 : 0);
            },
        };
        ActivitySource.AddActivityListener(listener);
        async Task<int> CountAsync(int from, int to)
        {
            await Surveys.SqlAsync(
                $"DO $$ BEGIN FOR i IN {from}..{to} LOOP EXECUTE 'CREATE VIEW v' || i || ' AS SELECT NULL::public.geometry(Point, 5254) AS geom'; END LOOP; END $$;"
            );
            Interlocked.Exchange(ref statements, 0);
            Assert.Equal(to, (await Surveys.RunAsync()).Tables.Length);
            return Volatile.Read(ref statements);
        }

        var one = await CountAsync(1, 1);
        var table = await CountAsync(2, 2) - one;
        var thousand = await CountAsync(3, 1000);

        Assert.Equal((2, 2), (one - table, thousand - (1000 * table)));
    }
}
