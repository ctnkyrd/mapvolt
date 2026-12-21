using System.Data.Common;
using Mapvolt.Core;
using Npgsql;
using static Mapvolt.Sources.PostGis.Tests.FunctionRefusalTests;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// How the source translates an error that PostgreSQL raised inside a function, and a PostGIS that is not where the
/// geometry type says. Without a database: the errors are made here as the driver makes them.
/// </summary>
public sealed class FunctionErrorTextTests : IAsyncDisposable
{
    private const string PostGis =
        "the functions of PostGIS were not found in the schema of the geometry type of the table. Check that PostGIS "
        + "is installed completely and up to date there (for an extension: ALTER EXTENSION postgis UPDATE).";

    private readonly Database _database = new(
        new SourceDefinition("city", "env:CITY_DB", GeometryEncoding.Twkb, 1.1),
        _ => "Host=db.invalid;Username=reader",
        new PostGisLimits()
    );

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    /// <summary>What PostgreSQL sends for an error in a function body: no place in our statement, one in the body.</summary>
    private static PostgresException InFunction(string sqlState, string? where) =>
        new(
            "relation \"secret_table\" does not exist",
            "ERROR",
            "ERROR",
            sqlState,
            position: 0,
            internalPosition: 19,
            internalQuery: "SELECT name FROM secret_table WHERE id = $1",
            where: where
        );

    private MapvoltException Read(PostgresException cause) =>
        _database.Translate(cause, "parcels", QueryPurpose.Features, layerIsKnown: true);

    /// <summary>The advice of the log, as the inner exception gives it.</summary>
    private static string Advice(MapvoltException error) =>
        Assert.IsAssignableFrom<DbException>(error.InnerException).Message;

    public static TheoryData<string, QueryPurpose> Codes =>
        new()
        {
            { "42P01", QueryPurpose.Map },
            { "42P01", QueryPurpose.Features },
            { "42P01", QueryPurpose.Count },
            { "42703", QueryPurpose.Features },
            { "42883", QueryPurpose.Map },
            { "42883", QueryPurpose.Count },
        };

    /// <summary>The database did answer: the code of PostgreSQL stays where source health looks for it.</summary>
    [Theory]
    [MemberData(nameof(Codes))]
    public void An_error_inside_a_function_at_a_read_is_not_stale_and_keeps_the_code_of_PostgreSQL(
        string sqlState,
        QueryPurpose purpose
    )
    {
        var cause = InFunction(sqlState, "SQL function \"label\" during inlining");

        var error = _database.Translate(cause, "parcels", purpose, layerIsKnown: true);

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal($"Source city, layer parcels: {ClientText}", error.Message);
        Assert.Null(error.StaleLayer);
        var advice = Assert.IsAssignableFrom<DbException>(error.InnerException);
        Assert.IsNotType<PostgresException>(advice);
        Assert.Equal(sqlState, advice.SqlState);
        Assert.Same(cause, advice.InnerException);
        Assert.Equal($"{LogText} PostgreSQL's context: SQL function \"label\" during inlining", advice.Message);
    }

    /// <summary>The inner lines can quote a body, which can hold a secret. Only the last line, the outermost call, is kept.</summary>
    [Fact]
    public void The_log_names_only_the_function_that_our_statement_called()
    {
        var error = Read(
            InFunction(
                "42P01",
                "SQL statement \"SELECT secret_value FROM t\"\nPL/pgSQL function s.inner(integer) line 3 at SQL statement\n"
                    + "PL/pgSQL function s.outer(integer) line 1 at RETURN\n"
            )
        );

        Assert.Equal(
            $"{LogText} PostgreSQL's context: PL/pgSQL function s.outer(integer) line 1 at RETURN",
            Advice(error)
        );
    }

    [Fact]
    public void The_line_of_context_is_cut_at_200_characters()
    {
        var where = $"SQL function \"{new string('f', 300)}\" during inlining";

        var advice = Advice(Read(InFunction("42P01", where)));

        Assert.Equal($"{LogText} PostgreSQL's context: {where[..200]}", advice);
    }

    /// <summary>The line of context after the advice, as the log gets it.</summary>
    private string Context(string where) =>
        Advice(Read(InFunction("42P01", where)))[$"{LogText} PostgreSQL's context: ".Length..];

    [Fact]
    public void A_line_of_exactly_200_characters_is_kept_whole()
    {
        var line = new string('a', 200);

        Assert.Equal(line, Context("inner\n" + line));
    }

    [Fact]
    public void A_line_of_201_characters_is_cut_to_200()
    {
        Assert.Equal(new string('a', 200), Context(new string('a', 201)));
    }

    /// <summary>The pair ends at the limit, so it stays whole.</summary>
    [Fact]
    public void A_pair_of_surrogates_that_ends_at_the_limit_is_kept()
    {
        Assert.Equal(new string('a', 198) + "\U0001F600", Context(new string('a', 198) + "\U0001F600b"));
    }

    /// <summary>The limit falls inside the pair, so the whole pair goes.</summary>
    [Fact]
    public void A_pair_of_surrogates_across_the_limit_is_dropped_whole()
    {
        Assert.Equal(new string('a', 199), Context(new string('a', 199) + "\U0001F600"));
    }

    /// <summary>Lines of only spaces and tabs at the end are not the outermost frame.</summary>
    [Fact]
    public void Lines_of_spaces_at_the_end_are_skipped()
    {
        Assert.Equal(
            "PL/pgSQL function f() line 1 at RETURN",
            Context("SQL statement \"x\"\nPL/pgSQL function f() line 1 at RETURN\n \t\n")
        );
    }

    /// <summary>A name in quotes can hold any character. A log line must stay one line.</summary>
    [Fact]
    public void Control_characters_in_the_line_of_context_become_spaces()
    {
        var advice = Advice(
            Read(
                InFunction("42P01", "first frame\nPL/pgSQL function s.\"a\tb\u001bc\u0007\"(integer) line 1 at RETURN")
            )
        );

        Assert.Equal(
            $"{LogText} PostgreSQL's context: PL/pgSQL function s.\"a b c \"(integer) line 1 at RETURN",
            advice
        );
        Assert.DoesNotContain(advice, char.IsControl);
    }

    /// <summary>CR, LF and CRLF each end a line. The last line that is not empty is kept, with no break left in it.</summary>
    [Theory]
    [InlineData("SQL statement \"SELECT secret_value FROM t\"\rPL/pgSQL function s.outer(integer) line 1 at RETURN")]
    [InlineData("SQL statement \"SELECT secret_value FROM t\"\r\nPL/pgSQL function s.outer(integer) line 1 at RETURN")]
    [InlineData(
        "SQL statement \"SELECT secret_value FROM t\"\r\nPL/pgSQL function s.outer(integer) line 1 at RETURN\r\n"
    )]
    [InlineData("SQL statement \"SELECT secret_value FROM t\"\rPL/pgSQL function s.outer(integer) line 1 at RETURN\r")]
    public void Every_kind_of_line_break_ends_a_line_of_context(string where)
    {
        var advice = Advice(Read(InFunction("42P01", where)));

        Assert.Equal($"{LogText} PostgreSQL's context: PL/pgSQL function s.outer(integer) line 1 at RETURN", advice);
        Assert.DoesNotContain('\r', advice);
        Assert.DoesNotContain('\n', advice);
    }

    /// <summary>NEL is a control character, not a line break, so it stays inside the line as a space.</summary>
    [Fact]
    public void A_next_line_character_inside_the_line_becomes_a_space()
    {
        var advice = Advice(
            Read(InFunction("42P01", "first frame\nPL/pgSQL function s.\"a\u0085b\"(integer) line 1 at RETURN"))
        );

        Assert.Equal($"{LogText} PostgreSQL's context: PL/pgSQL function s.\"a b\"(integer) line 1 at RETURN", advice);
        Assert.DoesNotContain('\u0085', advice);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Without_context_the_log_has_only_the_advice(string? where)
    {
        Assert.Equal(LogText, Advice(Read(InFunction("42P01", where))));
    }

    /// <summary>Not inside a function: at a name of our own statement, or behind a foreign table. As before.</summary>
    [Theory]
    [InlineData(15, 0)]
    [InlineData(0, 0)]
    public void An_error_outside_a_function_keeps_its_old_handling(int position, int internalPosition)
    {
        var cause = new PostgresException(
            "refused",
            "ERROR",
            "ERROR",
            "42P01",
            position: position,
            internalPosition: internalPosition
        );

        var error = Read(cause);

        Assert.Same(cause, error.InnerException);
        Assert.Equal(position > 0 ? "parcels" : null, error.StaleLayer);
        Assert.Equal(
            "Source city, layer parcels: the table has changed since the configuration was loaded. Ask the operator to check it.",
            error.Message
        );
    }

    /// <summary>
    /// A type that a function body names without its schema, such as an enum, is not found under the fixed path: no
    /// place in our statement, one in the body.
    /// </summary>
    private static PostgresException TypeInFunction() =>
        new(
            "type \"mood\" does not exist",
            "ERROR",
            "ERROR",
            PostgresErrorCodes.UndefinedObject,
            position: 0,
            internalPosition: 9,
            internalQuery: "SELECT 'happy'::mood::text",
            where: "SQL function \"mood_of\" during inlining"
        );

    [Fact]
    public void A_type_not_found_inside_a_function_at_a_read_gives_the_text_for_a_failing_function()
    {
        var cause = TypeInFunction();

        var error = Read(cause);

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal($"Source city, layer parcels: {ClientText}", error.Message);
        var advice = Assert.IsType<FunctionFailedException>(error.InnerException);
        Assert.Equal(PostgresErrorCodes.UndefinedObject, advice.SqlState);
        Assert.Same(cause, advice.InnerException);
        Assert.Equal($"{LogText} PostgreSQL's context: SQL function \"mood_of\" during inlining", advice.Message);
    }

    /// <summary>At the inspection the same error refuses the layer with the advice for a failing function.</summary>
    [Fact]
    public void A_type_not_found_inside_a_function_at_the_inspection_refuses_the_layer_with_advice()
    {
        Assert.True(Database.IsInFunction(TypeInFunction()));
    }

    /// <summary>A type that our own statement names, at a place in it: the type or the schema of PostGIS is gone.</summary>
    [Theory]
    [InlineData(null, "Source city, layer roads")]
    [InlineData(QueryPurpose.Map, "Source city, layer roads")]
    [InlineData(QueryPurpose.Features, "Source city, layer roads")]
    public void A_type_not_found_in_our_own_statement_points_to_the_installation_of_PostGIS(
        QueryPurpose? purpose,
        string where
    )
    {
        var cause = new PostgresException(
            "type \"public.geometry\" does not exist",
            "ERROR",
            "ERROR",
            PostgresErrorCodes.UndefinedObject,
            position: 12
        );

        var error = _database.Translate(cause, "roads", purpose);

        Assert.False(Database.IsInFunction(cause));
        Assert.Equal($"{where}: {PostGis}", error.Message);
        Assert.Same(cause, error.InnerException);
    }

    /// <summary>The inspection is the first to call PostGIS. A schema that is gone counts the same.</summary>
    [Theory]
    [InlineData(PostgresErrorCodes.UndefinedFunction, "roads", "Source city, layer roads")]
    [InlineData(PostgresErrorCodes.UndefinedObject, "roads", "Source city, layer roads")]
    [InlineData(PostgresErrorCodes.InvalidSchemaName, "roads", "Source city, layer roads")]
    [InlineData(PostgresErrorCodes.UndefinedFunction, null, "Source city")]
    public void A_missing_function_or_schema_at_the_inspection_points_to_the_installation_of_PostGIS(
        string sqlState,
        string? layer,
        string where
    )
    {
        var error = _database.Translate(
            new PostgresException("secret", "ERROR", "ERROR", sqlState, position: 12),
            layer
        );

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal($"{where}: {PostGis}", error.Message);
    }
}
