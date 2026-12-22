using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tables;
using Mapvolt.Testing;
using Npgsql;
using NpgsqlTypes;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The warning about roles that may create objects in the schema that holds PostGIS. Such a role can stop a layer with
/// a function of its own. The owner of the schema and the members of the owner role are trusted by design, so they are
/// never named. PostGIS stays in its schema here, so the question goes to schemas of this class, and the text is made
/// from the answer as the inspection makes it.
/// </summary>
public sealed class SchemaWritersTests : IAsyncLifetime
{
    private const string Schemas = "writers_open, writers_owned, writers_granted, writers_owner";

    private ForeignRole? _role;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Role => new NpgsqlConnectionStringBuilder(_role!.Connection).Username!;

    public async ValueTask InitializeAsync()
    {
        TestDatabase.ConnectionString(); // skips the test without a database
        _role = await ForeignRole.CreateAsync("UTC");
        await ReaderDatabase.RunAsync(
            $"""
            DROP SCHEMA IF EXISTS {Schemas} CASCADE;
            CREATE SCHEMA writers_open;
            GRANT CREATE ON SCHEMA writers_open TO PUBLIC;
            CREATE SCHEMA writers_owned AUTHORIZATION {Role};
            CREATE SCHEMA writers_granted;
            GRANT CREATE ON SCHEMA writers_granted TO {Role};
            CREATE SCHEMA writers_owner;
            """
        );
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync($"DROP SCHEMA IF EXISTS {Schemas} CASCADE");
        }

        if (_role is not null)
        {
            await _role.DisposeAsync();
        }
    }

    /// <summary>The question of the inspection, on a connection with the search path that the server uses.</summary>
    private static async Task<(bool EveryRole, string[]? Roles)> WritersAsync(string schema)
    {
        var text = new NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString())
        {
            Options = "-c search_path=pg_catalog,pg_temp -c default_transaction_read_only=on",
            Pooling = false,
        };
        await using var connection = new NpgsqlConnection(text.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(CatalogSql.SchemaWriters, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = schema, NpgsqlDbType = NpgsqlDbType.Text });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return (reader.GetBoolean(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<string[]>(1));
    }

    private static string? Warning(string schema, (bool EveryRole, string[]? Roles) writers) =>
        Inspector.SchemaWritersWarning("layer", schema, writers.EveryRole, writers.Roles);

    /// <summary>The schema is written as SQL in every place, so that the command can be pasted.</summary>
    private static string EveryRoleText(string schema) =>
        $"Layer layer: every role may create objects in schema {SqlName.Quote(schema)}, which holds PostGIS. One of "
        + "them could add a function there that stops this layer. Check first that no application creates objects in "
        + $"this schema. Then run REVOKE CREATE ON SCHEMA {SqlName.Quote(schema)} FROM PUBLIC;";

    /// <summary>The role is written as SQL in the sentence and in the command, which ends the text with no period.</summary>
    private static string RoleText(string role, string schema) =>
        $"Layer layer: the role {SqlName.Quote(role)} may create objects in schema {SqlName.Quote(schema)}, which holds PostGIS. It "
        + "could add a function there that stops this layer. If you do not trust it, run REVOKE CREATE ON SCHEMA "
        + $"{SqlName.Quote(schema)} FROM {SqlName.Quote(role)};";

    private static string RolesText(string roles, string schema) =>
        $"Layer layer: the roles {roles} may create objects in schema {SqlName.Quote(schema)}, which holds PostGIS. "
        + "Each of them could add a function there that stops this layer. If you do not trust one of them, run REVOKE "
        + $"CREATE ON SCHEMA {SqlName.Quote(schema)} FROM that role.";

    [Fact]
    public async Task A_schema_where_every_role_may_create_objects_gets_the_text_for_every_role()
    {
        var writers = await WritersAsync("writers_open");

        Assert.True(writers.EveryRole);
        Assert.Equal(EveryRoleText("writers_open"), Warning("writers_open", writers));
    }

    /// <summary>The owner of the schema is trusted, so it is not named. A schema of a superuser without grants has no other writer.</summary>
    [Theory]
    [InlineData("writers_owned")]
    [InlineData("writers_owner")]
    public async Task An_owner_is_not_named_and_nobody_else_may_so_there_is_no_warning(string schema)
    {
        var writers = await WritersAsync(schema);

        Assert.Equal((false, null), writers);
        Assert.Null(Warning(schema, writers));
    }

    [Fact]
    public async Task A_role_with_a_grant_is_named()
    {
        var writers = await WritersAsync("writers_granted");

        Assert.False(writers.EveryRole);
        Assert.Equal(new[] { Role }, writers.Roles);
        Assert.Equal(RoleText(Role, "writers_granted"), Warning("writers_granted", writers));
    }

    /// <summary>
    /// PostGIS is in the schema public of the test database. PostgreSQL 17 makes it owned by pg_database_owner, and the
    /// database belongs to a superuser here: nobody outside the trust boundary may create objects in it.
    /// </summary>
    [Fact]
    public async Task The_schema_that_holds_PostGIS_in_the_test_database_gives_no_warning_and_a_layer_none()
    {
        Assert.Equal((false, null), await WritersAsync("public"));
        await using var sources = ReaderDatabase.Sources();
        var facts = await sources.Get("city").InspectAsync(Layers.Layer($"{ReaderDatabase.Schema}.roads"), Ct);
        Assert.DoesNotContain(facts.Warnings, w =>
            w.Contains("may create objects in schema", StringComparison.Ordinal)
        );
    }

    /// <summary>
    /// The query names up to six roles: five are written, and a sixth means that there are more. Two or more names get
    /// the plural text, whose command names no role.
    /// </summary>
    [Theory]
    [InlineData(new[] { "a", "b" }, "\"a\", \"b\"")]
    [InlineData(new[] { "a", "b", "c", "d", "e" }, "\"a\", \"b\", \"c\", \"d\", \"e\"")]
    [InlineData(new[] { "a", "b", "c", "d", "e", "f" }, "\"a\", \"b\", \"c\", \"d\", \"e\" and others")]
    [InlineData(new[] { "App \"Reader\"", "b" }, "\"App \"\"Reader\"\"\", \"b\"")]
    public void Named_roles_are_written_up_to_five(string[] roles, string written)
    {
        Assert.Equal(RolesText(written, "gis"), Inspector.SchemaWritersWarning("layer", "gis", false, roles));
        Assert.Equal(
            RolesText(written, "My \"gis\""),
            Inspector.SchemaWritersWarning("layer", "My \"gis\"", false, roles)
        );
    }

    /// <summary>One role is named in the command, quoted as SQL, so the line ends in a command that can be pasted.</summary>
    [Theory]
    [InlineData("reader", "gis", "REVOKE CREATE ON SCHEMA \"gis\" FROM \"reader\";")]
    [InlineData(
        "App \"Reader\"",
        "My \"gis\"",
        "REVOKE CREATE ON SCHEMA \"My \"\"gis\"\"\" FROM \"App \"\"Reader\"\"\";"
    )]
    public void A_single_role_is_named_in_a_command_that_can_be_pasted(string role, string schema, string command)
    {
        var warning = Inspector.SchemaWritersWarning("layer", schema, false, [role]);

        Assert.Equal(RoleText(role, schema), warning);
        Assert.EndsWith(" run " + command, warning, StringComparison.Ordinal);
        Assert.Contains($"the role {SqlName.Quote(role)} may", warning, StringComparison.Ordinal);
    }

    /// <summary>When every role may, the list of the query only fills up with names and is not written.</summary>
    [Fact]
    public void Every_role_wins_over_the_list_and_nobody_gives_no_warning()
    {
        Assert.Equal(EveryRoleText("gis"), Inspector.SchemaWritersWarning("layer", "gis", true, ["a", "b"]));
        Assert.Equal(EveryRoleText("My \"gis\""), Inspector.SchemaWritersWarning("layer", "My \"gis\"", true, ["a"]));
        Assert.EndsWith(
            "Then run REVOKE CREATE ON SCHEMA \"My \"\"gis\"\"\" FROM PUBLIC;",
            Inspector.SchemaWritersWarning("layer", "My \"gis\"", true, null),
            StringComparison.Ordinal
        );
        Assert.Null(Inspector.SchemaWritersWarning("layer", "gis", false, null));
        Assert.Null(Inspector.SchemaWritersWarning("layer", "gis", false, []));
    }
}
