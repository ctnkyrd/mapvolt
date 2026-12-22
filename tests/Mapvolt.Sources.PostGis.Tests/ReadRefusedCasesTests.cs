using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;
using static Mapvolt.Sources.PostGis.Tests.ReadRefusedTests;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// More places where PostgreSQL can refuse a read: inside SQL functions, behind a foreign table, at a schema that was
/// renamed, and in reads that run at the same time. Each test drops what it made, also when it fails.
/// </summary>
public sealed class ReadRefusedCasesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LayerDefinition Layer(string name, string table) =>
        Layers.Layer(table, key: ["id"], extent: new Box(28, 40, 31, 43)) with
        {
            Name = name,
        };

    private static LayerQuery Page(LayerDefinition layer, LayerFacts facts) =>
        Features.Page(layer, facts, [.. facts.Columns.Select(c => c.Name).Except(facts.Key)]);

    /// <summary>Refused, with the error of PostgreSQL inside, raised outside our statement, and not stale.</summary>
    private static async Task AssertNotStaleAsync(IVectorSource source, LayerQuery query, string sqlState)
    {
        var (chunks, error) = await RefusedAsync(source, query);

        Assert.Empty(chunks);
        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        var inner = error.InnerException;
        while (inner is not (PostgresException or null))
        {
            inner = inner.InnerException; // the error of PostgreSQL can be wrapped in advice for the log
        }

        var postgres = Assert.IsType<PostgresException>(inner);
        Assert.Equal((sqlState, 0), (postgres.SqlState, postgres.Position));
        Assert.Null(error.StaleLayer);
    }

    private const string FunctionObjects = """
        DROP VIEW IF EXISTS reader_tests.refused_by_sql, reader_tests.refused_by_rows, reader_tests.refused_by_inline;
        DROP FUNCTION IF EXISTS reader_tests.refused_label(int), reader_tests.refused_rows_of(),
          reader_tests.refused_inline(int), reader_tests.refused_helper(int);
        DROP TABLE IF EXISTS reader_tests.refused_points, reader_tests.refused_lookup;
        """;

    /// <summary>A SQL function that is not inlined, one that returns rows, and one that is inlined.</summary>
    [Theory]
    [InlineData("refused_by_sql", "42P01")]
    [InlineData("refused_by_rows", "42P01")]
    [InlineData("refused_by_inline", "42883")]
    public async Task An_error_inside_a_sql_function_is_not_stale(string view, string sqlState)
    {
        try
        {
            await ReaderDatabase.RunAsync(
                FunctionObjects
                    + """
                    CREATE TABLE reader_tests.refused_points (id int PRIMARY KEY, geom geometry(Point, 4326));
                    INSERT INTO reader_tests.refused_points VALUES (1, 'SRID=4326;POINT(29 41)'), (2, 'SRID=4326;POINT(30 42)');
                    CREATE TABLE reader_tests.refused_lookup (id int PRIMARY KEY, name text, geom geometry(Point, 4326));
                    INSERT INTO reader_tests.refused_lookup SELECT id, 'n' || id, geom FROM reader_tests.refused_points;
                    CREATE FUNCTION reader_tests.refused_helper(int) RETURNS text LANGUAGE plpgsql IMMUTABLE
                      AS $$ BEGIN RETURN 'h' || $1; END $$;
                    CREATE FUNCTION reader_tests.refused_label(int) RETURNS text LANGUAGE sql STABLE
                      AS $$ SELECT name FROM reader_tests.refused_lookup WHERE id = $1 $$;
                    CREATE FUNCTION reader_tests.refused_inline(int) RETURNS text LANGUAGE sql IMMUTABLE
                      AS $$ SELECT reader_tests.refused_helper($1) $$;
                    CREATE FUNCTION reader_tests.refused_rows_of() RETURNS TABLE (id int, geom geometry) LANGUAGE sql STABLE
                      AS $$ SELECT id, geom FROM reader_tests.refused_lookup $$;
                    CREATE VIEW reader_tests.refused_by_sql AS
                      SELECT p.id, p.geom, reader_tests.refused_label(p.id) AS label FROM reader_tests.refused_points p;
                    CREATE VIEW reader_tests.refused_by_rows AS
                      SELECT id, geom::geometry(Point, 4326) AS geom FROM reader_tests.refused_rows_of();
                    CREATE VIEW reader_tests.refused_by_inline AS
                      SELECT p.id, p.geom, reader_tests.refused_inline(p.id) AS label FROM reader_tests.refused_points p;
                    """
            );
            await using var sources = ReaderDatabase.Sources();
            var source = sources.Get("city");
            var layer = Layer("labelled", "reader_tests." + view);
            var facts = await source.InspectAsync(layer, Ct);
            Assert.Equal(2, (await Features.ReadAsync(source, Page(layer, facts))).Rows.Count);

            await ReaderDatabase.RunAsync(
                view == "refused_by_inline"
                    ? "DROP FUNCTION reader_tests.refused_helper(int)"
                    : "DROP TABLE reader_tests.refused_lookup"
            );

            await AssertNotStaleAsync(source, Page(layer, facts), sqlState);
        }
        finally
        {
            await ReaderDatabase.RunAsync(FunctionObjects);
        }
    }

    private const string ForeignObjects = """
        DROP SCHEMA IF EXISTS refused_foreign CASCADE;
        DROP TABLE IF EXISTS reader_tests.refused_remote;
        """;

    /// <summary>
    /// A foreign table of postgres_fdw that reads a table of this database through a second connection. The extension,
    /// its server, the user mapping and the foreign table live in a schema of their own, which is dropped at the end.
    /// </summary>
    private static async Task CreateForeignAsync()
    {
        var builder = new NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString());
        await ReaderDatabase.RunAsync(
            ForeignObjects
                + $"""
                CREATE SCHEMA refused_foreign;
                CREATE EXTENSION postgres_fdw SCHEMA refused_foreign;
                CREATE SERVER refused_loop FOREIGN DATA WRAPPER postgres_fdw
                  OPTIONS (host '127.0.0.1', port '5432', dbname '{builder.Database}');
                CREATE USER MAPPING FOR CURRENT_USER SERVER refused_loop OPTIONS (user '{builder.Username}');
                CREATE TABLE reader_tests.refused_remote (id int PRIMARY KEY, geom geometry(Point, 4326), note text);
                INSERT INTO reader_tests.refused_remote VALUES
                  (1, 'SRID=4326;POINT(29 41)', 'a'), (2, 'SRID=4326;POINT(30 42)', 'b');
                CREATE FOREIGN TABLE refused_foreign.remote (id int, geom geometry(Point, 4326), note text)
                  SERVER refused_loop OPTIONS (schema_name 'reader_tests', table_name 'refused_remote');
                """
        );
    }

    /// <summary>
    /// The read has a request filter on id, as a page of a client has. A missing table gives no place in our statement
    /// and some context, so the log gets the advice for a name outside our statement. A missing column does not: the
    /// error of PostgreSQL itself is inside.
    /// </summary>
    [Theory]
    [InlineData("column", "42703")]
    [InlineData("table", "42P01")]
    public async Task A_remote_change_behind_a_foreign_table_is_not_stale(string what, string sqlState)
    {
        try
        {
            await CreateForeignAsync();
            await using var sources = ReaderDatabase.Sources();
            var source = sources.Get("city");
            var layer = Layer("remote", "refused_foreign.remote");
            var facts = await source.InspectAsync(layer, Ct);
            Assert.Equal(2, (await Features.ReadAsync(source, Page(layer, facts))).Rows.Count);

            await ReaderDatabase.RunAsync(
                what == "column"
                    ? "ALTER TABLE reader_tests.refused_remote DROP COLUMN note"
                    : "DROP TABLE reader_tests.refused_remote"
            );

            var page = Features.Page(layer, facts, ["note"], filter: new Compare("id", CompareOperator.Equal, 424242));
            await AssertNotStaleAsync(source, page, sqlState);
            var (_, error) = await RefusedAsync(source, page);
            if (what == "column")
            {
                Assert.IsType<PostgresException>(error.InnerException);
            }
            else
            {
                var postgres = (PostgresException)error.InnerException!.GetBaseException();
                Assert.True(
                    error.InnerException is FunctionFailedException,
                    $"SqlState={postgres.SqlState} Position={postgres.Position} "
                        + $"InternalPosition={postgres.InternalPosition} InternalQuery=[{postgres.InternalQuery}] "
                        + $"Where=[{postgres.Where}]"
                );
                var advice = (FunctionFailedException)error.InnerException;
                Assert.StartsWith(
                    "The database does not find a table or type, and the error does not come from a query that "
                        + "Mapvolt wrote.",
                    advice.Message,
                    StringComparison.Ordinal
                );
            }
        }
        finally
        {
            await ReaderDatabase.RunAsync(ForeignObjects);
        }
    }

    /// <summary>
    /// Without an extent the inspection reads rows of the foreign table, and so reaches the remote server. A remote
    /// table, database or server that is gone says nothing about our own source, and may come back. It is not a
    /// function that fails. For PostgreSQL each is an error, also a remote server that ends the login with FATAL.
    /// </summary>
    [Theory]
    [InlineData("DROP TABLE reader_tests.refused_remote", "42P01")]
    [InlineData("ALTER SERVER refused_loop OPTIONS (SET port '1')", "08001")]
    [InlineData("ALTER SERVER refused_loop OPTIONS (SET dbname 'mapvolt_nowhere')", "08001")]
    public async Task An_inspection_of_a_foreign_table_whose_remote_side_is_gone_is_busy(string sql, string state)
    {
        try
        {
            await CreateForeignAsync();
            await ReaderDatabase.RunAsync(sql);
            await using var sources = ReaderDatabase.Sources();

            var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
                await sources.Get("city").InspectAsync(Layers.Layer("refused_foreign.remote", key: ["id"]), Ct)
            );

            Assert.DoesNotContain("calls a function that fails", error.Message, StringComparison.Ordinal);
            var cause = Assert.IsType<PostgresException>(error.GetBaseException());
            Assert.Equal((state, "ERROR", ErrorKind.Busy), (cause.SqlState, cause.InvariantSeverity, error.Kind));
        }
        finally
        {
            await ReaderDatabase.RunAsync(ForeignObjects);
        }
    }

    /// <summary>The name of the schema is in our statement, so the read is stale, and the inspection then fails.</summary>
    [Fact]
    public async Task A_renamed_schema_is_stale_and_the_inspection_fails()
    {
        const string Drop =
            "DROP SCHEMA IF EXISTS refused_schema CASCADE; DROP SCHEMA IF EXISTS refused_renamed CASCADE;";
        try
        {
            await ReaderDatabase.RunAsync(
                Drop
                    + """
                    CREATE SCHEMA refused_schema;
                    CREATE TABLE refused_schema.points (id int PRIMARY KEY, geom geometry(Point, 4326));
                    INSERT INTO refused_schema.points VALUES (1, 'SRID=4326;POINT(29 41)');
                    """
            );
            await using var sources = ReaderDatabase.Sources();
            var source = sources.Get("city");
            var layer = Layer("moved", "refused_schema.points");
            var facts = await source.InspectAsync(layer, Ct);

            await ReaderDatabase.RunAsync("ALTER SCHEMA refused_schema RENAME TO refused_renamed");

            var (_, error) = await RefusedAsync(source, Layers.Query(layer, facts, Layers.Everything));
            Assert.Equal(Changed("moved"), error.Message);
            Assert.Equal("42P01", Assert.IsType<PostgresException>(error.InnerException).SqlState);
            Assert.Equal("moved", error.StaleLayer);
            var inspection = await Assert.ThrowsAsync<MapvoltException>(async () =>
                await source.InspectAsync(layer, Ct)
            );
            Assert.Equal(ErrorKind.InvalidParameter, inspection.Kind);
        }
        finally
        {
            await ReaderDatabase.RunAsync(Drop);
        }
    }

    /// <summary>
    /// Maps refused at the same time all name the layer until an inspection finds the table unchanged, and none after it.
    /// The column goes text, enum, text before the inspection, and enum again.
    /// </summary>
    [Fact]
    public async Task Concurrent_refusals_are_all_stale_before_the_inspection_and_none_after()
    {
        try
        {
            await CreateAsync();
            await using var sources = ReaderDatabase.Sources();
            var source = sources.Get("city");
            var layer = Styled(KindIsA);
            var query = Map(layer, await source.InspectAsync(layer, Ct), KindIsA);

            await ToEnumAsync();
            var before = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => RefusedAsync(source, query)));
            await ReaderDatabase.RunAsync($"ALTER TABLE {Table} ALTER COLUMN kind TYPE text USING kind::text");
            await source.InspectAsync(layer, Ct);
            await ToEnumAsync();
            var after = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => RefusedAsync(source, query)));

            Assert.All(before, r =>
                Assert.Equal(("refused", Changed("refused")), (r.Error.StaleLayer, r.Error.Message))
            );
            Assert.All(after, r => Assert.Equal(("42883", null), (Code(r.Error), r.Error.StaleLayer)));
            Assert.All(after, r => Assert.Equal(Missing("refused"), r.Error.Message));
        }
        finally
        {
            await ReaderDatabase.RunAsync($"DROP TABLE IF EXISTS {Table}; DROP TYPE IF EXISTS {KindType};");
        }

        static string? Code(MapvoltException error) => (error.InnerException as PostgresException)?.SqlState;
    }
}
