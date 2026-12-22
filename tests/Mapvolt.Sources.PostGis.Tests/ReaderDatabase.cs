using Mapvolt.Core;
using Mapvolt.Projection;
using Mapvolt.Testing;
using Npgsql;

[assembly: AssemblyFixture(typeof(Mapvolt.Sources.PostGis.Tests.ReaderDatabase))]
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The schema <c>reader_tests</c>: created before the first test, dropped after the last one. An advisory lock keeps a
/// second test run on the same database waiting until this one is finished, because it would drop the schema.
/// </summary>
public sealed class ReaderDatabase : IAsyncLifetime
{
    public const string Schema = "reader_tests";
    private const long RunLock = 7_203_114_002; // the acceptance tests have a schema and a number of their own

    private NpgsqlConnection? _run;

    public async ValueTask InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            return; // every test that needs the database skips itself with a reason
        }

        // No pool: closing ends the session and with it the lock.
        _run = new NpgsqlConnection($"{TestDatabase.ConnectionString()};Pooling=false");
        await _run.OpenAsync();
        await using (
            var wait = new NpgsqlCommand($"SET lock_timeout = '10min'; SELECT pg_advisory_lock({RunLock})", _run)
            {
                CommandTimeout = 0,
            }
        )
        {
            await wait.ExecuteNonQueryAsync();
        }
        await RunAsync(
            $"DROP SCHEMA IF EXISTS {Schema} CASCADE; CREATE SCHEMA {Schema}; SET search_path = {Schema}, public; {Seed}"
        );
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        }
        if (_run is not null)
        {
            await _run.DisposeAsync();
        }
    }

    /// <summary>Runs SQL of the tests on a connection that has nothing to do with the reader.</summary>
    public static async Task RunAsync(string sql)
    {
        await using var connection = await ConnectAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    public static async Task<List<T>> ListAsync<T>(string sql)
    {
        await using var connection = await ConnectAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 120 };
        await using var reader = await command.ExecuteReaderAsync();
        var found = new List<T>();
        while (await reader.ReadAsync())
        {
            found.Add(reader.GetFieldValue<T>(0));
        }

        return found;
    }

    public static PostGisSources Sources(
        GeometryEncoding transfer = GeometryEncoding.Twkb,
        PostGisLimits? limits = null,
        string? connection = null,
        IProjection? projection = null
    )
    {
        var text = connection ?? TestDatabase.ConnectionString();
        return new PostGisSources(
            [new SourceDefinition("city", "env:CITY_DB", transfer, 1.1)],
            reference => reference == "env:CITY_DB" ? text : null,
            projection ?? new ClosedFormProjection(),
            limits ?? new PostGisLimits()
        );
    }

    private static async Task<NpgsqlConnection> ConnectAsync()
    {
        var connection = new NpgsqlConnection(TestDatabase.ConnectionString());
        await connection.OpenAsync();
        return connection;
    }

    private const string Seed = """
        CREATE TABLE roads (id bigint PRIMARY KEY, class text, lanes int, tunnel boolean, geom geometry(LineString, 3857));
        INSERT INTO roads
          SELECT i, (ARRAY['motorway', 'primary', 'secondary', 'footway', 'path', NULL])[1 + i % 6], i % 5, i % 7 = 0,
                 ST_SetSRID(ST_MakeLine(ST_MakePoint(i, i), ST_MakePoint(i + 10.123, i + 5.456)), 3857)
          FROM generate_series(1, 5000) i;
        CREATE INDEX ON roads USING gist (geom);
        ANALYZE roads;

        CREATE TABLE never_analysed (code text NOT NULL UNIQUE, geom geometry(Point, 4326)) WITH (autovacuum_enabled = false);
        INSERT INTO never_analysed VALUES ('a', 'SRID=4326;POINT(29 41)'), ('b', 'SRID=4326;POINT(45 36)');

        CREATE TABLE no_key (name text, geom geometry(Point, 3857));
        INSERT INTO no_key SELECT 'n' || i, ST_SetSRID(ST_MakePoint(i, 0), 3857) FROM generate_series(1, 10) i;
        ANALYZE no_key;

        CREATE TABLE parcels (district int, number text, geom geometry(MultiPolygon, 3857), centre geometry(Point, 3857),
                              PRIMARY KEY (district, number)) PARTITION BY LIST (district);
        CREATE TABLE parcels_1 PARTITION OF parcels FOR VALUES IN (1);
        CREATE TABLE parcels_2 PARTITION OF parcels FOR VALUES IN (2);
        INSERT INTO parcels SELECT 1 + i % 2, i, ST_Multi(ST_MakeEnvelope(i, 0, i + 1, 1, 3857)), ST_SetSRID(ST_MakePoint(i, 0), 3857)
          FROM generate_series(1, 100) i;
        CREATE INDEX ON parcels_1 USING gist (geom);
        CREATE INDEX ON parcels_2 USING gist (geom);
        ANALYZE parcels;

        CREATE TABLE loose (geom geometry(Point, 3857)) PARTITION BY RANGE (ST_X(geom));
        CREATE TABLE loose_1 PARTITION OF loose FOR VALUES FROM (0) TO (10);
        CREATE TABLE loose_2 PARTITION OF loose FOR VALUES FROM (10) TO (100);
        INSERT INTO loose SELECT ST_SetSRID(ST_MakePoint(i, 0), 3857) FROM generate_series(1, 20) i;

        CREATE VIEW road_view AS SELECT id, class, geom FROM roads;
        CREATE VIEW road_view_untyped AS SELECT id, class, ST_Translate(geom, 0, 0) AS geom FROM roads;
        CREATE MATERIALIZED VIEW road_matview AS SELECT * FROM roads WITH DATA;
        CREATE UNIQUE INDEX ON road_matview (id);
        ANALYZE road_matview; -- else autovacuum does it at a random moment, and the extent has another source
        CREATE VIEW pid_a AS SELECT pg_backend_pid() AS id, 'SRID=3857;POINT(1 1)'::geometry(Point, 3857) AS geom;
        CREATE VIEW pid_b AS SELECT * FROM pid_a;
        CREATE VIEW pid_c AS SELECT * FROM pid_a;
        CREATE VIEW slow AS SELECT 1 AS id, 'SRID=3857;POINT(1 1)'::geometry(Point, 3857) AS geom WHERE pg_sleep(30) IS NOT NULL;

        -- Inside the schema, so that dropping the schema takes the extension and the server with it.
        CREATE EXTENSION file_fdw SCHEMA reader_tests;
        CREATE SERVER reader_tests_files FOREIGN DATA WRAPPER file_fdw;
        CREATE FOREIGN TABLE abroad (name text, geom geometry(Point, 3857)) SERVER reader_tests_files
          OPTIONS (program 'printf "a;SRID=3857%sPOINT(1 1)\nb;SRID=3857%sPOINT(2 2)\n" "\\;" "\\;"', format 'text', delimiter ';');
        """;
}
