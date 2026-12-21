using System.Data.Common;
using System.Text.RegularExpressions;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tables;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Views whose functions write a table or a function without its schema. They work with the search path that the
/// connection text of the source names, and fail with the one that the server fixes. A failure that planning shows
/// refuses the layer at the inspection, with advice that carries no text of PostgreSQL. A failure that only running
/// shows refuses the read, with a short text for the client and the advice and one line of context for the log.
/// </summary>
public sealed class FunctionRefusalTests : IAsyncLifetime
{
    private const string Schema = "pinned_fn";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Created with the search path that the bodies expect, which the server never uses for reading.
    private const string Setup = $""""
        DROP SCHEMA IF EXISTS {Schema} CASCADE;
        CREATE SCHEMA {Schema};
        SET search_path = {Schema}, public;
        CREATE TABLE points (id int PRIMARY KEY, geom geometry(Point, 4326));
        INSERT INTO points VALUES (1, 'SRID=4326;POINT(29 41)'), (2, 'SRID=4326;POINT(30 42)');
        CREATE TABLE lookup (id int PRIMARY KEY, name text);
        INSERT INTO lookup VALUES (1, 'one'), (2, 'two');
        CREATE TABLE gone (id int, geom geometry(Point, 4326));
        CREATE FUNCTION helper(int) RETURNS text LANGUAGE plpgsql IMMUTABLE AS $$ BEGIN RETURN 'h' || $1; END $$;
        CREATE FUNCTION bare_label(int) RETURNS text LANGUAGE sql STABLE AS $$ SELECT name FROM lookup WHERE id = $1 $$;
        CREATE FUNCTION bare_key(int) RETURNS text LANGUAGE sql IMMUTABLE AS $$ SELECT helper($1) $$;
        CREATE FUNCTION bare_rows() RETURNS TABLE (id int, geom geometry) LANGUAGE sql STABLE AS $$ SELECT id, geom FROM points $$;
        CREATE FUNCTION gone_rows() RETURNS TABLE (id int, geom geometry) LANGUAGE sql STABLE
          AS $$ SELECT id, geom FROM {Schema}.gone $$;
        CREATE FUNCTION inner_label(int) RETURNS text LANGUAGE plpgsql STABLE
          AS $$ BEGIN RETURN (SELECT name FROM lookup WHERE id = $1 AND 'body-marker' <> ''); END $$;
        CREATE FUNCTION outer_label(int) RETURNS text LANGUAGE plpgsql STABLE AS $$ BEGIN RETURN {Schema}.inner_label($1); END $$;
        CREATE VIEW "Main Street" AS SELECT p.id, p.geom, bare_label(p.id) AS label FROM points p;
        CREATE VIEW from_rows AS SELECT id, geom::geometry(Point, 4326) AS geom FROM bare_rows();
        CREATE VIEW from_gone AS SELECT id, geom::geometry(Point, 4326) AS geom FROM gone_rows();
        CREATE VIEW keyed AS SELECT bare_key(p.id) AS code, p.geom FROM points p;
        CREATE VIEW "V ""w""" AS SELECT p.id, p.geom, bare_label(p.id) AS label FROM points p;
        CREATE VIEW labelled AS SELECT p.id, p.geom, outer_label(p.id) AS label FROM points p;
        CREATE VIEW nested AS SELECT * FROM labelled;
        CREATE TYPE mood AS ENUM ('happy', 'sad');
        SET check_function_bodies = off;
        CREATE FUNCTION mood_of(int) RETURNS text LANGUAGE sql STABLE AS $$ SELECT 'happy'::mood::text $$;
        CREATE FUNCTION mood_run(int) RETURNS text LANGUAGE plpgsql STABLE AS $$ BEGIN RETURN 'happy'::mood::text; END $$;
        CREATE FUNCTION by_rowtype(int) RETURNS text LANGUAGE plpgsql STABLE
          AS $$ DECLARE r lookup%ROWTYPE; BEGIN RETURN 'x'; END $$;
        CREATE FUNCTION by_column_type(int) RETURNS text LANGUAGE plpgsql STABLE
          AS $$ DECLARE v lookup.name%TYPE; BEGIN RETURN 'x'; END $$;
        CREATE FUNCTION by_declared_type(int) RETURNS text LANGUAGE plpgsql STABLE
          AS $$ DECLARE v mood; BEGIN RETURN 'x'; END $$;
        CREATE FUNCTION by_regclass(int) RETURNS text LANGUAGE plpgsql STABLE
          AS $$ DECLARE n text := 'lookup'; BEGIN RETURN n::pg_catalog.regclass::pg_catalog.text; END $$;
        CREATE FUNCTION geom_of(int, geometry) RETURNS geometry LANGUAGE plpgsql STABLE
          AS $$ DECLARE r lookup%ROWTYPE; BEGIN RETURN $2; END $$;
        CREATE FUNCTION in_missing_schema(int) RETURNS text LANGUAGE sql STABLE
          AS $$ SELECT name FROM no_such_schema.lookup WHERE id = $1 $$;
        CREATE FUNCTION type_in_missing_schema(int) RETURNS text LANGUAGE sql STABLE
          AS $$ SELECT 'happy'::no_such_schema.mood::text $$;
        RESET check_function_bodies;
        CREATE VIEW moody AS SELECT p.id, p.geom, mood_of(p.id) AS mood FROM points p;
        CREATE VIEW moody_run AS SELECT p.id, p.geom, mood_run(p.id) AS mood FROM points p;
        CREATE VIEW rowtyped AS SELECT p.id, p.geom, by_rowtype(p.id) AS label FROM points p;
        CREATE VIEW column_typed AS SELECT p.id, p.geom, by_column_type(p.id) AS label FROM points p;
        CREATE VIEW declared AS SELECT p.id, p.geom, by_declared_type(p.id) AS label FROM points p;
        CREATE VIEW regclassed AS SELECT p.id, p.geom, by_regclass(p.id) AS label FROM points p;
        CREATE VIEW rowtyped_geom AS SELECT p.id, geom_of(p.id, p.geom) AS geom FROM points p;
        CREATE VIEW schema_gone AS SELECT p.id, p.geom, in_missing_schema(p.id) AS label FROM points p;
        CREATE VIEW type_schema_gone AS SELECT p.id, p.geom, type_in_missing_schema(p.id) AS label FROM points p;
        DROP TABLE gone;
        """";

    /// <summary>The search path that the functions were written for. A source must ignore it.</summary>
    private static string Connection =>
        new NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString())
        {
            SearchPath = $"{Schema},public",
        }.ConnectionString;

    internal const string ClientText =
        "a function that the table or view calls failed in the database. Ask the operator to check the log.";

    internal const string LogText =
        "The database does not find a name in a function that a table or view of this layer calls. Most likely the "
        + "name has no schema: Mapvolt reads with the search path pg_catalog. Write the schema of each name in that "
        + "function, or give the function its own search path: ALTER FUNCTION ... SET search_path = ...";

    /// <summary>
    /// The advice of the log for a name that the database does not find outside our statement, when PostgreSQL gives no
    /// place in a function body: a name that PL/pgSQL resolves while it compiles a function, one that a function looks up
    /// at run time, or a table on the remote server of a foreign table.
    /// </summary>
    internal const string OutsideLogText =
        "The database does not find a table or type, and the error does not come from a query that Mapvolt wrote. It "
        + "comes from something that a table or view of this layer uses, such as a function or a foreign table. "
        + "PostgreSQL's context, at the end of this line, shows which. If it shows a command for a remote server, the "
        + "remote table of a foreign table is missing or has changed: check it on the remote server. If it names a "
        + "function, the name most likely has no schema: Mapvolt reads with the search path pg_catalog. Write the "
        + "schema of each name in that function, or give the function its own search path: ALTER FUNCTION ... SET "
        + "search_path = ...";

    /// <summary>The refusal of the inspection, with <c>{t}</c> as schema.name and <c>{q}</c> as SQL, both parts quoted.</summary>
    internal static string Refused(string layer, string table, string quoted) =>
        $"Layer {layer}: {table} calls a function that fails with the search path pg_catalog, which Mapvolt always "
        + "uses and psql usually does not. For PostgreSQL's message, which names the function, run in psql as the "
        + "database role of this source: BEGIN READ ONLY; SET LOCAL search_path = pg_catalog, pg_temp; "
        + $"SELECT * FROM {quoted} LIMIT 1; ROLLBACK; This shows the error in most cases, but not when the function "
        + "fails only for some rows. Then write the schema of each name in that function that lacks one, or give the "
        + "function its own search path with ALTER FUNCTION ... SET search_path.";

    public async ValueTask InitializeAsync()
    {
        TestDatabase.ConnectionString(); // skips the test without a database
        await ReaderDatabase.RunAsync(Setup);
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        }
    }

    private static LayerDefinition Layer(string table, params string[] key) =>
        Layers.Layer(table, key: key, extent: new Box(28, 40, 31, 43)) with
        {
            Name = "street",
        };

    /// <summary>
    /// An inlined SQL function with a bare table name, which planning finds; one that returns rows, which already
    /// fails at the estimate of rows; and one whose table was dropped before the inspection, which today is called a
    /// changed table.
    /// </summary>
    [Theory]
    [InlineData($"{Schema}.\"Main Street\"", "Main Street", "\"Main Street\"", "42P01")]
    [InlineData($"{Schema}.from_rows", "from_rows", "\"from_rows\"", "42P01")]
    [InlineData($"{Schema}.from_gone", "from_gone", "\"from_gone\"", "42P01")]
    public async Task A_view_whose_function_fails_when_planned_is_refused_with_advice(
        string table,
        string name,
        string quoted,
        string sqlState
    )
    {
        await using var sources = ReaderDatabase.Sources(connection: Connection);

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(Layer(table, "id"), Ct)
        );

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Equal(Refused("street", $"{Schema}.{name}", $"\"{Schema}\".{quoted}"), error.Message);
        Assert.Equal(sqlState, Cause(error).SqlState);
        Assert.DoesNotContain("lookup", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("points", error.Message, StringComparison.Ordinal);
    }

    /// <summary>The words that make psql show the error must come in this order, and the path must stay local.</summary>
    [Fact]
    public async Task The_advice_sets_the_path_only_inside_a_read_only_transaction()
    {
        await using var sources = ReaderDatabase.Sources(connection: Connection);

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(Layer($"{Schema}.\"Main Street\"", "id"), Ct)
        );

        var begin = error.Message.IndexOf("BEGIN READ ONLY;", StringComparison.Ordinal);
        var path = error.Message.IndexOf("SET LOCAL search_path = pg_catalog, pg_temp;", StringComparison.Ordinal);
        var end = error.Message.IndexOf("ROLLBACK;", StringComparison.Ordinal);
        Assert.True(begin >= 0 && begin < path && path < end, error.Message);
    }

    /// <summary>The key comes from an inlined function that calls another one without its schema: not a missing order.</summary>
    [Fact]
    public async Task A_key_from_a_function_with_a_name_without_schema_is_refused_and_not_called_unordered()
    {
        await using var sources = ReaderDatabase.Sources(connection: Connection);

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(Layer($"{Schema}.keyed", "code"), Ct)
        );

        Assert.Equal(Refused("street", $"{Schema}.keyed", $"\"{Schema}\".\"keyed\""), error.Message);
        Assert.Equal("42883", Cause(error).SqlState);
    }

    /// <summary>
    /// The order check alone, without the plan of the columns before it, on the key of the same view. The function inside
    /// the key is missing, not an order of its type, so the error of PostgreSQL comes out and does not read as "no order".
    /// </summary>
    [Fact]
    public async Task The_order_check_of_a_key_lets_an_error_inside_its_function_through()
    {
        var layer = Layer($"{Schema}.keyed", "code");
        await using var connection = await RawConnection.OpenAsync("pg_catalog, pg_temp");
        var catalog = new Catalog(connection, Ct);
        var table = await catalog.FindTableAsync(layer);

        var error = await Assert.ThrowsAsync<PostgresException>(() => catalog.HasOrderAsync(table, ["code"]));

        Assert.Equal(("42883", 0), (error.SqlState, error.Position));
        Assert.True(error.InternalPosition > 0, $"{error.InternalPosition}");
    }

    /// <summary>A name with a quote in it is doubled in the SQL of the refusal, so that psql takes it as written.</summary>
    [Fact]
    public async Task The_function_refusal_quotes_odd_names_so_that_psql_takes_them()
    {
        await using var sources = ReaderDatabase.Sources(connection: Connection);

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(Layer($"{Schema}.\"V \"\"w\"\"\"", "id"), Ct)
        );

        Assert.Equal(Refused("street", $"{Schema}.V \"w\"", $"\"{Schema}\".\"V \"\"w\"\"\""), error.Message);
    }

    /// <summary>
    /// PL/pgSQL fails only when it runs, so the inspection passes and the read is refused. The client gets the short
    /// text. The log gets the advice and the last line of PostgreSQL's context, which names the function that our
    /// statement called and holds no text of a function body.
    /// </summary>
    [Theory]
    [InlineData("labelled")]
    [InlineData("nested")]
    public async Task A_function_that_fails_when_it_runs_refuses_the_read_and_names_the_outer_function_in_the_log(
        string view
    )
    {
        await using var sources = ReaderDatabase.Sources(connection: Connection);
        var source = sources.Get("city");
        var layer = Layer($"{Schema}.{view}", "id");
        var facts = await source.InspectAsync(layer, Ct);

        var (_, error) = await ReadRefusedTests.RefusedAsync(source, Features.Page(layer, facts, ["label"]));

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal($"Source city, layer street: {ClientText}", error.Message);
        Assert.Null(error.StaleLayer);
        var advice = Assert.IsAssignableFrom<DbException>(error.InnerException);
        Assert.IsNotType<PostgresException>(advice);
        var postgres = Assert.IsType<PostgresException>(advice.InnerException);
        Assert.Equal(("42P01", "42P01", 0), (advice.SqlState, postgres.SqlState, postgres.Position));
        Assert.Matches(
            $"^{Regex.Escape(LogText)} PostgreSQL's context: PL/pgSQL function ({Schema}\\.)?outer_label\\(integer\\) line 1 at RETURN$",
            advice.Message
        );
        Assert.DoesNotContain("body-marker", advice.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("inner_label", advice.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// An inlined SQL function that names an enum without its schema. Planning parses the body under the fixed path, so
    /// the type is not found inside the function, and the inspection refuses the layer.
    /// </summary>
    [Fact]
    public async Task A_view_whose_inlined_function_names_a_type_without_schema_is_refused_with_advice()
    {
        await using var sources = ReaderDatabase.Sources(connection: Connection);

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(Layer($"{Schema}.moody", "id"), Ct)
        );

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Equal(Refused("street", $"{Schema}.moody", $"\"{Schema}\".\"moody\""), error.Message);
        var cause = Cause(error);
        Assert.Equal(("42704", 0), (cause.SqlState, cause.Position));
        Assert.True(cause.InternalPosition > 0, $"{cause.InternalPosition}");
        Assert.DoesNotContain(
            "mood",
            error.Message.Replace("moody", "", StringComparison.Ordinal),
            StringComparison.Ordinal
        );
    }

    /// <summary>PL/pgSQL parses the expression only when it runs, so the inspection passes and the read is refused.</summary>
    [Fact]
    public async Task A_function_that_names_a_type_without_schema_when_it_runs_refuses_the_read()
    {
        await using var sources = ReaderDatabase.Sources(connection: Connection);
        var source = sources.Get("city");
        var layer = Layer($"{Schema}.moody_run", "id");
        var facts = await source.InspectAsync(layer, Ct);

        var (_, error) = await ReadRefusedTests.RefusedAsync(source, Features.Page(layer, facts, ["mood"]));

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal($"Source city, layer street: {ClientText}", error.Message);
        var advice = Assert.IsType<FunctionFailedException>(error.InnerException);
        var postgres = Assert.IsType<PostgresException>(advice.InnerException);
        Assert.Equal(("42704", "42704", 0), (advice.SqlState, postgres.SqlState, postgres.Position));
        Assert.Matches(
            $"^{Regex.Escape(LogText)} PostgreSQL's context: PL/pgSQL function ({Schema}\\.)?mood_run\\(integer\\) line 1 at RETURN$",
            advice.Message
        );
    }

    /// <summary>
    /// PL/pgSQL resolves the names of a DECLARE section when it compiles the function, at its first call, so the
    /// inspection passes and the read is refused. For a table, a row type, a column type, and a name that the function
    /// looks up at run time, PostgreSQL gives no place in the body. For a bare type it does.
    /// </summary>
    [Theory]
    [InlineData("rowtyped", true, "compilation of PL/pgSQL function \"by_rowtype\" near line 1")]
    [InlineData("column_typed", true, "compilation of PL/pgSQL function \"by_column_type\" near line 1")]
    [InlineData("regclassed", true, $"PL/pgSQL function {Schema}.by_regclass(integer) line 1 at RETURN")]
    [InlineData("declared", false, "compilation of PL/pgSQL function \"by_declared_type\" near line 1")]
    public async Task A_name_that_a_plpgsql_function_resolves_without_schema_refuses_the_read_with_advice(
        string view,
        bool outside,
        string context
    )
    {
        await using var sources = ReaderDatabase.Sources(connection: Connection);
        var source = sources.Get("city");
        var layer = Layer($"{Schema}.{view}", "id");
        var facts = await source.InspectAsync(layer, Ct);

        var (_, error) = await ReadRefusedTests.RefusedAsync(source, Features.Page(layer, facts, ["label"]));

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal($"Source city, layer street: {ClientText}", error.Message);
        Assert.Null(error.StaleLayer);
        var advice = Assert.IsType<FunctionFailedException>(error.InnerException);
        Assert.Equal($"{(outside ? OutsideLogText : LogText)} PostgreSQL's context: {context}", advice.Message);
    }

    /// <summary>The geometry is computed by such a function, and the column has no SRID, so the inspection reads rows.</summary>
    [Fact]
    public async Task A_geometry_from_a_plpgsql_function_with_a_name_without_schema_is_refused_at_the_inspection()
    {
        await using var sources = ReaderDatabase.Sources(connection: Connection);
        var layer = Layers.Layer($"{Schema}.rowtyped_geom", key: ["id"]) with { Name = "street" };

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(layer, Ct)
        );

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Equal(Refused("street", $"{Schema}.rowtyped_geom", $"\"{Schema}\".\"rowtyped_geom\""), error.Message);
    }

    /// <summary>A schema missing inside a function of the view, for a table or for a type, is not about PostGIS.</summary>
    [Theory]
    [InlineData("schema_gone", "42P01")]
    [InlineData("type_schema_gone", "3F000")]
    public async Task A_schema_missing_inside_a_function_does_not_blame_postgis(string view, string sqlState)
    {
        await using var sources = ReaderDatabase.Sources(connection: Connection);

        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await sources.Get("city").InspectAsync(Layer($"{Schema}.{view}", "id"), Ct)
        );

        Assert.Equal(Refused("street", $"{Schema}.{view}", $"\"{Schema}\".\"{view}\""), error.Message);
        Assert.Equal(sqlState, Cause(error).SqlState);
    }

    private static PostgresException Cause(Exception error)
    {
        for (var inner = error.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (inner is PostgresException postgres)
            {
                return postgres;
            }
        }

        throw new Xunit.Sdk.XunitException($"No error of PostgreSQL behind: {error.Message}");
    }
}
