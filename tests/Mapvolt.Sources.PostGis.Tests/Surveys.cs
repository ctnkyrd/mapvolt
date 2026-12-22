using System.Diagnostics;
using Mapvolt.Core;
using Mapvolt.Projection;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The two schemas of the survey tests, new for each test, and one line of text for each surveyed table. The name of
/// the second begins with <c>pg</c>, but not with <c>pg_</c>: as a pattern of LIKE, <c>pg_</c> would take it as well.
/// </summary>
internal static class Surveys
{
    public const string Schema = "survey_tests";
    public const string Second = "pgsurvey_tests";
    private const string Drop = $"SET client_min_messages = warning; DROP SCHEMA IF EXISTS {Schema}, {Second} CASCADE;";

    public static async ValueTask CreateAsync()
    {
        TestDatabase.ConnectionString(); // skips the test without a database
        await ReaderDatabase.RunAsync($"{Drop} CREATE SCHEMA {Schema}; CREATE SCHEMA {Second};");
    }

    public static async ValueTask DropAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync(Drop);
        }
    }

    /// <summary>Runs SQL of the owner of the tables. A name without a schema lies in <see cref="Schema"/>.</summary>
    public static Task SqlAsync(string sql) => ReaderDatabase.RunAsync($"SET search_path = {Schema}, public; {sql}");

    /// <summary>The connection text of the test database with something else in it.</summary>
    public static string Connection(Action<NpgsqlConnectionStringBuilder> change)
    {
        var text = new NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString());
        change(text);
        return text.ConnectionString;
    }

    /// <param name="options">Null: the schema <see cref="Schema"/> with the default limits.</param>
    /// <param name="connection">Null: that of the test database. Empty: the reference has no value.</param>
    /// <param name="ct">Null: the token of the test.</param>
    /// <param name="refusePowerful">False: the test connection is a superuser, which the public method refuses.</param>
    /// <param name="progress">Gets the number of checked tables and that of all listed ones.</param>
    /// <param name="systems">Null: the server's own projection.</param>
    public static Task<Survey> RunAsync(
        SurveyOptions? options = null,
        string? connection = null,
        CancellationToken? ct = null,
        bool refusePowerful = false,
        Action<int, int>? progress = null,
        IProjection? systems = null
    )
    {
        var text = connection ?? TestDatabase.ConnectionString();
        var source = new SourceDefinition("city", "env:CITY_DB", GeometryEncoding.Twkb, 1.1);
        var projection = systems ?? new ClosedFormProjection();
        var chosen = options ?? new SurveyOptions(Schema);
        var token = ct ?? TestContext.Current.CancellationToken;
        return refusePowerful
            ? PostGisSurvey.RunAsync(source, Resolve, projection, chosen, progress, token)
            : PostGisSurvey.RunAsync(source, Resolve, projection, chosen, progress, refusePowerful: false, token);

        string? Resolve(string reference) => reference == "env:CITY_DB" && text.Length > 0 ? text : null;
    }

    /// <summary>The survey ends without a result, and for this reason.</summary>
    public static async Task<SurveyException> StopsAsync(SurveyStop reason, Task<Survey> survey)
    {
        var error = await Assert.ThrowsAsync<SurveyException>(() => survey);
        Assert.Equal(reason, error.Reason);
        return error;
    }

    public static string[] Lines(Survey survey) => [.. survey.Tables.Select(Line)];

    /// <summary>For example <c>roads geom: 3857 Line key id</c> or <c>parcels geom: OtherSrid 5254</c>.</summary>
    public static string Line(SurveyedTable table)
    {
        var start = $"{table.Name} {table.Geometry}: ";
        var end =
            (table.OtherGeometries.IsEmpty ? "" : $", also {string.Join(", ", table.OtherGeometries)}")
            + (table.RightsOnColumns ? ", rights on columns" : "")
            + (table.RowSecurity ? ", row security" : "");
        if (table.Problem is { } problem)
        {
            Assert.Null(table.Facts);
            Assert.DoesNotMatch("^(Layer|Source) ", problem.Text); // there is no layer yet
            return start + problem.Kind + (problem.Srid is { } srid ? $" {srid}" : "") + end;
        }

        var facts = table.Facts;
        Assert.NotNull(facts);
        Assert.Equal(table.Geometry, facts.GeometryColumn);
        return start
            + $"{facts.Crs.Id["EPSG:".Length..]} {facts.OnlyKind?.ToString() ?? "any"}"
            + (facts.Key.IsEmpty ? "" : $" key {string.Join(", ", facts.Key)}")
            + (table.SridFromRows is { } found ? $", rows say {found}" : "")
            + end;
    }

    /// <summary>Waits for what the database or a socket does by itself, and fails when it never comes.</summary>
    public static async Task UntilAsync(Func<Task<bool>> holds, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!await holds())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"60 s and not yet: {what}");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    public static Task AllClosedAsync(StallingProxy proxy) =>
        UntilAsync(() => Task.FromResult(proxy.Live == 0), "all connections are closed");
}

/// <summary>
/// A lock, closed from the start, that stops every view with <see cref="Condition"/> when its rows are read. So a test
/// acts at a known moment of a survey.
/// </summary>
internal sealed class Gate : IAsyncDisposable
{
    private const string Key = "7203114003";
    public const string Condition = $"WHERE pg_advisory_xact_lock_shared({Key}) IS NOT NULL";
    public const string View = $"AS SELECT 'SRID=3857;POINT(1 1)'::geometry(Point, 3857) AS geom {Condition};";

    private const string Waiting =
        $"FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND (classid::bigint << 32) + objid::bigint = {Key}";

    private readonly NpgsqlConnection _holder = new($"{TestDatabase.ConnectionString()};Pooling=false");

    public static async Task<Gate> CloseAsync()
    {
        var gate = new Gate();
        await gate._holder.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand($"SELECT pg_advisory_lock({Key})", gate._holder);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        return gate;
    }

    /// <summary>Ends when this many statements stand at the gate. A survey that ends before is an error.</summary>
    public static Task ReachedAsync(int count, Task survey) =>
        Surveys.UntilAsync(
            async () =>
            {
                Assert.False(survey.IsCompleted, $"the survey ended before: {survey.Exception}");
                return (await ReaderDatabase.ListAsync<long>($"SELECT count(*) {Waiting}"))[0] == count;
            },
            $"{count} statements at the gate"
        );

    /// <summary>The database ends one of the connections at the gate, and it is gone when this ends.</summary>
    public static async Task EndOneConnectionAsync() =>
        Assert.Equal(
            [true],
            await ReaderDatabase.ListAsync<bool>($"SELECT pg_terminate_backend(pid, 30000) {Waiting} LIMIT 1")
        );

    /// <summary>Opens the gate for good.</summary>
    public ValueTask DisposeAsync() => _holder.DisposeAsync();
}
