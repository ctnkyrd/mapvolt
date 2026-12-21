using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A role with CREATE on any schema of the search path of the connection can add an operator <c>=(oid, regnamespace)</c>.
/// pg_catalog has none with these types, so PostgreSQL would choose it for a bare <c>=</c> between these types, from any
/// place in the path. The question whether a type is PostgreSQL's own must not depend on it: section 10 of the
/// specification, under Types. Here the planted operator says yes to every schema, and the schema that holds it is the
/// last one in the <c>Search Path</c> of the connection text. The source ignores a <c>Search Path</c> in its text, so these
/// tests show that such a path, even one that names a planted schema, changes nothing. That no statement of the source
/// can reach a planted object through any search path is shown statement by statement in
/// <see cref="HostileSearchPathTests"/>. Three schemas of this class only, so that no other class ever sees the planted
/// operator.
/// </summary>
public sealed class BorrowedTypeNamePlantedOperatorTests : IAsyncLifetime
{
    private const string Types = "planted_types_a";
    private const string Labels = "planted_types_b";
    private const string Planted = "planted_ops";
    private const string Table = $"{Types}.t";
    private const string Keyed = $"{Types}.keyed";
    private const string Admin = "1,\"admin\":true";
    private const string Forged = "{\"a\":1},\"id\":\"forged\",\"b\":{\"c\":1}";

    // citext may already be installed in another schema of the database, where IF NOT EXISTS leaves it. So the column
    // of the real citext takes the schema in which the extension really is.
    private const string Setup = $$"""
        DROP SCHEMA IF EXISTS {{Types}}, {{Labels}}, {{Planted}} CASCADE;
        CREATE EXTENSION IF NOT EXISTS citext SCHEMA reader_tests;
        CREATE SCHEMA {{Types}};
        CREATE SCHEMA {{Labels}};
        CREATE SCHEMA {{Planted}};
        CREATE TYPE {{Types}}.int4 AS RANGE (subtype = pg_catalog.int4, multirange_type_name = {{Types}}.citext);
        CREATE TYPE {{Types}}.json AS ENUM ('{"a":1},"id":"forged","b":{"c":1}');
        CREATE TYPE {{Types}}.int8 AS ENUM ('9');
        CREATE TYPE {{Types}}.bool AS (a text);
        CREATE TYPE {{Types}}.geography AS (a text);
        CREATE TYPE {{Types}}.geometry AS ENUM ('g');
        CREATE DOMAIN {{Types}}.dj AS {{Types}}.json;
        CREATE DOMAIN {{Types}}.ok AS pg_catalog.int4;
        CREATE TYPE {{Labels}}.int4 AS ENUM ('1,"admin":true', 'a', 'abcd');
        CREATE TABLE {{Table}} (
          id pg_catalog.int4 PRIMARY KEY, geom geometry(Point, 4326), r {{Types}}.int4, mr {{Types}}.citext,
          j {{Types}}.json, ja {{Types}}.json[], l {{Types}}.int8, b {{Types}}.bool, gg {{Types}}.geography,
          g {{Types}}.geometry, dj {{Types}}.dj, ok {{Types}}.ok, n {{Labels}}.int4, rj json);
        DO $$ BEGIN
          EXECUTE pg_catalog.format('ALTER TABLE {{Table}} ADD COLUMN rc %I.citext', (
            SELECT n.nspname FROM pg_catalog.pg_extension e
            JOIN pg_catalog.pg_namespace n ON n.oid OPERATOR(pg_catalog.=) e.extnamespace
            WHERE e.extname OPERATOR(pg_catalog.=) 'citext'));
        END $$;
        INSERT INTO {{Table}} VALUES (1, 'SRID=4326;POINT(29 41)', '[1,5)', '{[1,5)}', '{"a":1},"id":"forged","b":{"c":1}',
          ARRAY['{"a":1},"id":"forged","b":{"c":1}']::{{Types}}.json[], '9', ROW('x'), ROW('y'), 'g',
          '{"a":1},"id":"forged","b":{"c":1}', 7, '1,"admin":true', '{"k": 1}', 'AbC');
        CREATE TABLE {{Keyed}} (id {{Labels}}.int4 PRIMARY KEY, geom geometry(Point, 4326));
        INSERT INTO {{Keyed}} VALUES ('a', 'SRID=4326;POINT(29 41)'), ('abcd', 'SRID=4326;POINT(30 41)');
        CREATE FUNCTION {{Planted}}.always(oid, regnamespace) RETURNS boolean LANGUAGE sql IMMUTABLE AS 'SELECT true';
        CREATE OPERATOR {{Planted}}.= (LEFTARG = oid, RIGHTARG = regnamespace, FUNCTION = {{Planted}}.always);
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The connection of the source, with the schema of the planted operator at the end of its search path.</summary>
    private static string Connection =>
        new NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString())
        {
            SearchPath = $"public,{Planted}",
        }.ConnectionString;

    public async ValueTask InitializeAsync()
    {
        TestDatabase.ConnectionString(); // skips the test without a database
        await ReaderDatabase.RunAsync(Setup);
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync($"DROP SCHEMA IF EXISTS {Types}, {Labels}, {Planted} CASCADE");
        }
    }

    /// <summary>Without this the tests below would prove nothing: the planted operator is the one that a bare = finds.</summary>
    [Fact]
    public async Task The_planted_operator_answers_a_bare_equal_on_this_connection()
    {
        await using var connection = new NpgsqlConnection(Connection);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            $"SELECT t.typnamespace = 'pg_catalog'::pg_catalog.regnamespace FROM pg_catalog.pg_type t "
                + $"WHERE t.oid OPERATOR(pg_catalog.=) '{Labels}.int4'::pg_catalog.regtype",
            connection
        );

        Assert.Equal(true, await command.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task A_borrowed_name_counts_by_its_kind_also_with_a_planted_operator()
    {
        await using var sources = ReaderDatabase.Sources(connection: Connection);
        var facts = await sources.Get("city").InspectAsync(Layers.Layer(Table), Ct);

        Assert.Equal("geom", facts.GeometryColumn);
        Assert.Equal(GeometryKind.Point, facts.OnlyKind);
        Assert.Equal("EPSG:4326", facts.Crs.Id);
        Assert.Equal(
            [
                ("id", AttributeType.Int32),
                ("r", AttributeType.Text),
                ("mr", AttributeType.Text),
                ("j", AttributeType.Text),
                ("ja", AttributeType.Text),
                ("l", AttributeType.Text),
                ("b", AttributeType.Text),
                ("gg", AttributeType.Text),
                ("g", AttributeType.Text),
                ("dj", AttributeType.Text),
                ("ok", AttributeType.Int32),
                ("n", AttributeType.Text),
                ("rj", AttributeType.Json),
                ("rc", AttributeType.Text),
            ],
            facts.Columns.Select(c => (c.Name, c.Type))
        );
    }

    /// <summary>An enum, also behind a domain, compares as text, as in <see cref="BorrowedTypeNameTests"/>.</summary>
    [Theory]
    [InlineData("n", Admin)]
    [InlineData("j", Forged)]
    [InlineData("dj", Forged)]
    [InlineData("l", "9")]
    [InlineData("g", "g")]
    [InlineData("rc", "AbC")]
    public async Task An_enum_with_a_borrowed_name_compares_as_text_also_with_a_planted_operator(
        string column,
        string value
    )
    {
        var page = await Features.ReadAsync(
            Layers.Layer(Table),
            [column],
            filter: new Compare(column, CompareOperator.Equal, value),
            connection: Connection
        );

        var row = Assert.Single(page.Rows);
        Assert.Equal(["1", value], row.Values);
    }

    /// <summary>A range, a multirange, an array and a composite type cannot be compared, as in <see cref="BorrowedTypeNameTests"/>.</summary>
    [Theory]
    [InlineData("r")]
    [InlineData("mr")]
    [InlineData("ja")]
    [InlineData("b")]
    [InlineData("gg")]
    public async Task Another_type_with_a_borrowed_name_cannot_be_compared_also_with_a_planted_operator(string column)
    {
        var error = await Assert.ThrowsAsync<MapvoltException>(async () =>
            await Features.ReadAsync(
                Layers.Layer(Table),
                [column],
                filter: new Compare(column, CompareOperator.Equal, "x"),
                connection: Connection
            )
        );

        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Equal($"A condition is not valid: column {column} cannot be compared.", error.Message);
    }

    /// <summary>A key of an enum named int4 is a text key: a map reads both rows, each with a key of its own.</summary>
    [Fact]
    public async Task A_key_of_an_enum_named_int4_is_text_also_with_a_planted_operator()
    {
        var layer = Layers.Layer(Keyed);
        await using var sources = ReaderDatabase.Sources(connection: Connection);
        var source = sources.Get("city");
        var facts = await source.InspectAsync(layer, Ct);

        Assert.Equal(["id"], facts.Key);
        Assert.Equal([("id", AttributeType.Text)], facts.Columns.Select(c => (c.Name, c.Type)));
        var map = await Layers.ReadAsync(source, [Layers.Query(layer, facts, Layers.Everything)], ct: Ct);
        Assert.Equal((2, 0), (map.Rows, map.Skipped));
        Assert.Equal(2, map.Shapes.Select(shape => shape.Key).Distinct().Count());
    }
}
