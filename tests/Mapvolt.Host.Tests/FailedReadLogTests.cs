using System.Text.RegularExpressions;
using static Mapvolt.Host.Tests.WfsHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The started program with PostGIS: a row that changes after the start makes the read of its layer fail. The line of
/// the log says which request, which layer and which code, and holds nothing of the row.
/// </summary>
[Collection(WfsHostDatabase.Collection)]
public sealed class FailedReadLogTests
{
    private const string Schema = WfsHostDatabase.Schema;
    private const string Value = "Zq7RowValue";

    private static string Map(string layer) =>
        $"/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS={layer}&STYLES=&CRS=EPSG:3857&BBOX=0,0,10,10"
        + "&WIDTH=64&HEIGHT=64&FORMAT=image/png";

    private static async Task ExpectAsync(HostProcess host, string path, int status)
    {
        var (got, body, answer) = await GetAsync(host, path);
        answer.Dispose();
        Assert.True(got == status, $"{got} instead of {status} for {path}\n{body}\n{host.Output}");
    }

    /// <summary>The one line about a request that fails with 503, and the answer has nothing of the row either.</summary>
    private static async Task<string> FailedLineAsync(HostProcess host, string path)
    {
        var (status, body, answer) = await GetAsync(host, path);
        answer.Dispose();
        Assert.True(status == 503, $"{status} instead of 503 for {path}\n{body}\n{host.Output}");
        Assert.DoesNotContain(Value, body, StringComparison.Ordinal);
        var id = RequestId(body);
        Assert.NotNull(id);
        string[] Lines() => [.. host.Output.Split('\n').Where(l => l.Contains(id, StringComparison.Ordinal))];
        await LoopRig.UntilAsync(() => Lines().Length > 0, $"a line with {id}"); // it comes through a pipe
        return Assert.Single(Lines());
    }

    [Fact]
    public async Task The_line_of_a_failed_read_has_the_request_the_layer_and_the_code_but_no_value_of_the_row()
    {
        await WfsHostDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Schema}.notes CASCADE;
            CREATE TABLE {Schema}.notes (id integer PRIMARY KEY, note text, geom geometry(Point, 3857));
            INSERT INTO {Schema}.notes VALUES (1, '1', 'SRID=3857;POINT(5 5)');
            CREATE VIEW {Schema}.readings AS SELECT id, geom FROM {Schema}.notes WHERE note::integer > 0;
            CREATE OR REPLACE FUNCTION {Schema}.checked(note text) RETURNS boolean LANGUAGE plpgsql AS
              $$ BEGIN IF note <> '1' THEN RAISE EXCEPTION 'bad note %', note; END IF; RETURN true; END $$;
            CREATE VIEW {Schema}.checks AS SELECT id, geom FROM {Schema}.notes WHERE {Schema}.checked(note);
            """
        );
        await using var host = await StartAsync(
            layers: $$"""
              readings: { source: db, table: {{Schema}}.readings, key: id }
              checks: { source: db, table: {{Schema}}.checks, key: id }
            """
        );
        foreach (var layer in new[] { "readings", "checks" })
        {
            await ExpectAsync(host, Map(layer), 200);
            await ExpectAsync(host, Page(layer), 200);
        }

        await WfsHostDatabase.RunAsync($"UPDATE {Schema}.notes SET note = '{Value}'");
        foreach (var (layer, code) in new[] { ("readings", "22P02"), ("checks", "P0001") })
        {
            foreach (var path in new[] { Map(layer), Page(layer) })
            {
                var line = await FailedLineAsync(host, path);

                Assert.Contains(code, line, StringComparison.Ordinal);
                Assert.Contains(ForeignErrorLineTests.NotShown, line, StringComparison.Ordinal);
                Assert.Matches(new Regex($@"[Ss]ource db, layer {layer}\b"), line);
            }
        }
        Assert.DoesNotContain(Value, await host.StopAsync(), StringComparison.Ordinal);
    }

    /// <summary>
    /// The advice for a function that names a table without its schema is longer than 500 characters, and what PostgreSQL
    /// says about the place comes last. It is a text of ours, so nothing cuts it.
    /// </summary>
    [Fact]
    public async Task The_advice_about_a_function_is_written_to_its_end()
    {
        await WfsHostDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Schema}.words, {Schema}.marks CASCADE;
            CREATE TABLE {Schema}.words (word text);
            CREATE TABLE {Schema}.marks (id integer PRIMARY KEY, geom geometry(Point, 3857));
            INSERT INTO {Schema}.marks VALUES (1, 'SRID=3857;POINT(5 5)');
            CREATE OR REPLACE FUNCTION {Schema}.worded(id integer) RETURNS boolean LANGUAGE plpgsql AS
              $$ DECLARE w {Schema}.words.word%TYPE; BEGIN RETURN true; END $$;
            CREATE VIEW {Schema}.worded_marks AS SELECT id, geom FROM {Schema}.marks WHERE {Schema}.worded(id);
            """
        );
        await using var host = await StartAsync(
            layers: $"  worded: {{ source: db, table: {Schema}.worded_marks, key: id }}"
        );
        await ExpectAsync(host, Map("worded"), 200);

        // A changed function is compiled again in every session.
        await WfsHostDatabase.RunAsync($"DROP TABLE {Schema}.words; ALTER FUNCTION {Schema}.worded(integer) COST 101");
        foreach (var path in new[] { Map("worded"), Page("worded") })
        {
            var line = await FailedLineAsync(host, path);

            Assert.Contains("42P01", line, StringComparison.Ordinal);
            Assert.Matches("PostgreSQL's context: compilation of PL/pgSQL function \"worded\" near line [0-9]+", line);
        }
    }
}
