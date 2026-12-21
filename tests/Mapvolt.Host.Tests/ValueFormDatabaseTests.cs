using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.WfsOverDatabase;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A column whose type changes under a running server. The server keeps the type that it inspected, so the values that
/// PostgreSQL sends no longer have that type's form. Such a value is null in GeoJSON, left out in GML, and text for
/// JSON, and the operator gets one Warning per column. Each test has its own table in the schema of the rig.
/// </summary>
public sealed class ValueFormDatabaseTests(WfsDatabase database) : IClassFixture<WfsDatabase>
{
    private const string Layer = "forms";

    /// <summary>The columns of the table but the key and the geometry, in its order.</summary>
    private static readonly string[] _columns = ["n", "b", "j", "d", "f", "dd", "lt", "it"];
    private readonly WfsDatabase _database = database;

    private static string Q(string more = "") =>
        $"SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:{Layer}&COUNT=10{more}";

    private static string Table(string name) => $"{WfsDatabase.Schema}.{name}";

    /// <summary>Two rows with a column of each type that has a form.</summary>
    private static async Task<WfsOverDatabase> CreateAsync(string table)
    {
        await WfsDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Table(table)};
            CREATE TABLE {Table(table)} (id int4 PRIMARY KEY, geom geometry(Point, 4326), n int4, b bool, j json,
                d numeric, f float8, dd date, lt timestamp, it timestamptz);
            INSERT INTO {Table(table)} VALUES
                (1, 'SRID=4326;POINT(1 1)', 1, true, '{"{"}"a":1{"}"}', 1.5, 2.5, '2026-01-02', '2026-01-02 03:04:05',
                    '2026-01-02 03:04:05+00'),
                (2, 'SRID=4326;POINT(2 2)', 2, false, '[2]', 2.5, 3.5, '2026-01-03', '2026-01-03 04:05:06',
                    '2026-01-03 04:05:06+00');
            """
        );
        return await StartAsync(WfsOverDatabase.Layer(Layer, table));
    }

    /// <summary>The five columns become text, with values that would change the page if they were written raw.</summary>
    private static Task RetypeToTextAsync(string table) =>
        WfsDatabase.RunAsync(
            $"""
            ALTER TABLE {Table(table)} ALTER COLUMN n TYPE text, ALTER COLUMN b TYPE text, ALTER COLUMN j TYPE text,
                ALTER COLUMN d TYPE text, ALTER COLUMN f TYPE text;
            UPDATE {Table(
                table
            )} SET n = '1,"admin":true', b = 'true{"}"}]{"}"}', j = '{"{"}"a":1{"}"},"x":{"{"}"b":2{"}"}',
                d = '1,"y":2', f = 'Infinity' WHERE id = 1;
            UPDATE {Table(table)} SET n = 'Infinity', b = 't', j = 'not json', d = '1e5', f = 'NaN,"z":1' WHERE id = 2;
            """
        );

    [Fact]
    public async Task Values_of_columns_retyped_to_text_are_null_left_out_or_text()
    {
        await using var server = await CreateAsync("value_forms_text");
        var before = await PropertiesAsync(server);
        string[] typed =
        [
            "1",
            "true",
            "{\"a\":1}",
            "1.5",
            "2.5",
            "\"2026-01-02\"",
            "\"2026-01-02T03:04:05\"",
            "\"2026-01-02T03:04:05Z\"",
        ];
        Assert.Equal(typed, _columns.Select(name => before[0].GetProperty(name).GetRawText()));
        var warnings = Warnings(server).Count;

        await RetypeToTextAsync("value_forms_text");
        var after = await PropertiesAsync(server);
        var page = await GmlAsync(server);

        Assert.All(after, row =>
            Assert.Equal(["id", .. _columns], row.EnumerateObject().Select(m => m.Name)) // the key is a property too
        );
        foreach (var (row, json) in after.Zip(["{\"a\":1},\"x\":{\"b\":2}", "not json"]))
        {
            Assert.All(["n", "b", "d", "f"], name => Assert.Equal(JsonValueKind.Null, row.GetProperty(name).ValueKind));
            Assert.Equal(json, row.GetProperty("j").GetString());
        }
        Assert.All(page, row => Assert.DoesNotContain(row, e => e.Name.LocalName is "n" or "b" or "d"));
        Assert.Equal(["INF", null], page.Select(row => Value(row, "f"))); // Infinity is a word of float8, then no form
        Assert.Equal(["{\"a\":1},\"x\":{\"b\":2}", "not json"], page.Select(row => Value(row, "j")));
        Assert.Equal(
            [("n", 2L, 1L), ("b", 2L, 1L), ("j", 2L, 1L), ("d", 2L, 1L), ("f", 1L, 1L)], // Infinity is a word of float8
            Warnings(server)
                .Skip(warnings)
                .Select(w => (w.Column, w.Values, w.Pages))
                .OrderBy(w => "nbjdf".IndexOf(w.Column![0]))
        );
        Assert.All(Warnings(server), w => Assert.Equal(Layer, w.Layer));
        Assert.Equal(warnings + 5, Warnings(server).Count); // the second request, in GML, logs nothing
        Assert.DoesNotContain(server.Log.OfMapvolt, line => line.Level >= LogLevel.Error);
        AssertNoValue(server, "admin", "not json", "NaN,\"z\"");
    }

    [Fact]
    public async Task Values_of_an_integer_column_retyped_to_float8_are_null_unless_they_are_integers()
    {
        await using var server = await CreateAsync("value_forms_float");
        await WfsDatabase.RunAsync(
            $"""
            ALTER TABLE {Table("value_forms_float")} ALTER COLUMN n TYPE float8;
            UPDATE {Table("value_forms_float")} SET n = 'Infinity' WHERE id = 1;
            UPDATE {Table("value_forms_float")} SET n = 1.5 WHERE id = 2;
            INSERT INTO {Table("value_forms_float")} (id, geom, n) VALUES (3, 'SRID=4326;POINT(3 3)', 3);
            """
        );

        var rows = await PropertiesAsync(server);
        var page = await GmlAsync(server);

        Assert.Equal(["null", "null", "3"], rows.Select(row => row.GetProperty("n").GetRawText()));
        Assert.Equal([null, null, "3"], page.Select(row => Value(row, "n")));
        Assert.Equal([("n", 2L, 1L)], Warnings(server).Select(w => (w.Column, w.Values, w.Pages)));
    }

    /// <summary>Inspection gives the new types, so the values are texts again and nothing is reported.</summary>
    [Fact]
    public async Task A_new_inspection_ends_a_retype()
    {
        await (await CreateAsync("value_forms_new")).DisposeAsync();
        await RetypeToTextAsync("value_forms_new");
        await using var server = await StartAsync(WfsOverDatabase.Layer(Layer, "value_forms_new"));

        var rows = await PropertiesAsync(server);
        var page = await GmlAsync(server);
        var (status, schema, response) = await server.GetAsync(
            $"SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType&TYPENAMES=mapvolt:{Layer}"
        );
        response.Dispose();

        string[][] stored =
        [
            ["1,\"admin\":true", "true}]}", "{\"a\":1},\"x\":{\"b\":2}", "1,\"y\":2", "Infinity"],
            ["Infinity", "t", "not json", "1e5", "NaN,\"z\":1"],
        ];
        string[] names = ["n", "b", "j", "d", "f"];
        Assert.Equal(stored, rows.Select(row => names.Select(name => row.GetProperty(name).GetString()!).ToArray()));
        Assert.Equal(stored, page.Select(row => names.Select(name => Value(row, name)!).ToArray()));
        Assert.Equal(200, status);
        var types = XElement
            .Parse(schema)
            .Descendants()
            .Where(e => e.Name.LocalName == "element" && names.Contains((string?)e.Attribute("name")))
            .Select(e => ((string)e.Attribute("name")!, (string?)e.Attribute("type")));
        Assert.Equal(
            names.Select(name => (name, (string?)"xsd:string")),
            types.OrderBy(t => Array.IndexOf(names, t.Item1))
        );
        Assert.Empty(Warnings(server));
    }

    /// <summary>PostgreSQL formats the text after such a retype, so it injects nothing, but the instant may be wrong.</summary>
    [Fact]
    public async Task Values_of_date_and_time_columns_retyped_to_each_other_are_null_and_left_out()
    {
        await using var server = await CreateAsync("value_forms_dates");
        await WfsDatabase.RunAsync(
            $"ALTER TABLE {Table("value_forms_dates")} ALTER COLUMN dd TYPE timestamptz, ALTER COLUMN lt TYPE date, "
                + "ALTER COLUMN it TYPE timestamp"
        );

        var rows = await PropertiesAsync(server);
        var page = await GmlAsync(server);

        foreach (var name in new[] { "dd", "lt", "it" })
        {
            Assert.All(rows, row => Assert.Equal(JsonValueKind.Null, row.GetProperty(name).ValueKind));
            Assert.All(page, row => Assert.Null(Value(row, name)));
        }
        Assert.Equal(
            [("dd", 2L, 1L), ("it", 2L, 1L), ("lt", 2L, 1L)],
            Warnings(server).Select(w => (w.Column, w.Values, w.Pages)).Order()
        );
    }

    /// <summary>The properties of each feature, by key.</summary>
    private static async Task<List<JsonElement>> PropertiesAsync(WfsOverDatabase server)
    {
        var (status, body, response) = await server.GetAsync(Q("&OUTPUTFORMAT=application/geo%2Bjson"));
        response.Dispose();
        Assert.True(status == 200, $"{status}\n{body}");
        return
        [
            .. JsonDocument
                .Parse(body)
                .RootElement.GetProperty("features")
                .EnumerateArray()
                .OrderBy(feature => feature.GetProperty("id").GetString(), StringComparer.Ordinal)
                .Select(feature => feature.GetProperty("properties")),
        ];
    }

    /// <summary>The child elements of each feature, by key.</summary>
    private static async Task<List<List<XElement>>> GmlAsync(WfsOverDatabase server)
    {
        var (status, body, response) = await server.GetAsync(Q());
        response.Dispose();
        Assert.True(status == 200, $"{status}\n{body}");
        return
        [
            .. XElement
                .Parse(body)
                .Elements(XNamespace.Get("http://www.opengis.net/wfs/2.0") + "member")
                .Select(member => member.Elements().Single())
                .OrderBy(
                    feature => (string?)feature.Attributes().First(a => a.Name.LocalName == "id"),
                    StringComparer.Ordinal
                )
                .Select(feature => feature.Elements().ToList()),
        ];
    }

    private static string? Value(List<XElement> row, string name) =>
        row.SingleOrDefault(element => element.Name.LocalName == name)?.Value;

    /// <summary>Warnings that name a column, with the numbers their values begin with (10, or "10 pages").</summary>
    private static List<(string? Layer, string? Column, long Values, long Pages)> Warnings(WfsOverDatabase server) =>
        [
            .. server
                .Log.OfMapvolt.Where(line => line.Level == LogLevel.Warning && line.Field("Column") is not null)
                .Select(line =>
                    (line.Field("Layer"), line.Field("Column"), Number(line, "Values"), Number(line, "Pages"))
                ),
        ];

    private static long Number(Line line, string name)
    {
        var digits = new string([.. (line.Field(name) ?? "").TakeWhile(c => char.IsAsciiDigit(c) || c == ',')]);
        return long.TryParse(digits.Replace(",", "", StringComparison.Ordinal), out var number) ? number : -1;
    }

    private static void AssertNoValue(WfsOverDatabase server, params string[] values) =>
        Assert.DoesNotContain(server.Log.OfMapvolt, line =>
            values.Any(value =>
                line.Text.Contains(value, StringComparison.Ordinal)
                || line.Fields.Any(field => $"{field.Value}".Contains(value, StringComparison.Ordinal))
            )
        );
}
