using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The path of the document comes from the operator and not from a connection, so it stays readable with its line and
/// column, also when a database, a user or a password has a name that is in it: <c>/etc/mapvolt/mapvolt.yaml</c> and a
/// database <c>mapvolt</c>. The message after it is masked as every other text. The built program runs.
/// </summary>
public sealed class ReadablePathTests
{
    private const string Hidden = "***";
    private static readonly string Key = TestKey.Make(new Random(8803)).Key;

    /// <summary>The client has the name of a private value, so its warning shows whether messages are masked.</summary>
    private static string Document(string client, string table) => $$"""
        version: 1
        sources:
          city: { type: postgis, connection: "env:CITY_DB" }
        clients:
          {{client}}: {}
        layers:
          roads: { source: city, table: {{table}}, access: { public: all } }
        """;

    private static Task<HostProcess> StartAsync(
        string document,
        string connection,
        string name,
        bool untilReady = true
    ) =>
        HostProcess.StartAsync(document, new Dictionary<string, string> { ["CITY_DB"] = connection }, untilReady, name);

    /// <summary>The start of the line that warns about the client, without the private name in it.</summary>
    private static string OfClient(string path) => $"Configuration: {path}:5:3: clients.{Hidden}: ";

    private static void AssertHas(string output, string text) =>
        Assert.True(output.Contains(text, StringComparison.Ordinal), $"Not found: {text}\nIn:\n{output}");

    [Theory]
    [InlineData("Database=mapvolt;Username=reader")]
    [InlineData("Database=gis;Username=mapvolt")]
    [InlineData("Database=mapvolt;Username=mapvolt;Password=3")] // the line and the column are 3
    public async Task The_path_in_a_warning_is_readable_and_the_message_is_masked(string connection)
    {
        var document = Document("mapvolt", "t.roads");
        await using var host = await StartAsync(
            document,
            $"Host=127.0.0.1;Port=1;{connection}",
            "mapvolt/mapvolt.yaml"
        );

        var output = await host.StopAsync();

        AssertHas(output, $"Configuration: {host.File}:3:3: sources.city: ");
        AssertHas(output, OfClient(host.File));
        Assert.DoesNotContain("clients.mapvolt", output, StringComparison.Ordinal);
    }

    /// <summary>Somebody pasted an access key where a folder belongs.</summary>
    [Fact]
    public async Task An_access_key_in_the_path_is_still_masked()
    {
        const string Connection = "Host=127.0.0.1;Port=1;Database=mapvolt;Username=mapvolt";
        await using var host = await StartAsync(
            Document("mapvolt", "t.roads"),
            Connection,
            $"mapvolt/{Key}/mapvolt.yaml"
        );

        var output = await host.StopAsync();

        Assert.DoesNotContain(Key[AccessKey.Prefix.Length..], output, StringComparison.Ordinal);
        AssertHas(output, OfClient(host.File.Replace(Key, $"{AccessKey.Prefix}{Hidden}")));
    }

    /// <summary>
    /// The table is dropped while the server runs. The error of the driver names it, and with it the database; the next
    /// round then warns that the layer does not fit. After that a new start with the same document is refused.
    /// </summary>
    [Fact]
    public async Task A_later_warning_and_a_refusal_have_a_readable_path_and_the_driver_error_is_masked()
    {
        var connection = TestDatabase.ConnectionString();
        var database = new NpgsqlConnectionStringBuilder(connection).Database!;
        var schema = $"readable_{Guid.NewGuid():N}";
        var (document, name) = (Document(database, $"{schema}.{database}_roads"), $"{database}/{Key}/mapvolt.yaml");
        await using var data = NpgsqlDataSource.Create(connection);
        async Task RunAsync(string sql)
        {
            await using var command = data.CreateCommand(sql);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await RunAsync($"CREATE SCHEMA {schema}");
        try
        {
            await RunAsync(
                $"CREATE TABLE {schema}.{database}_roads (id int PRIMARY KEY, geom geometry(Point, 3857));"
                    + $"INSERT INTO {schema}.{database}_roads VALUES (1, 'SRID=3857;POINT(5 5)')"
            );
            await using var host = await StartAsync(document, connection, name);
            var path = host.File.Replace(Key, $"{AccessKey.Prefix}{Hidden}");
            await RunAsync($"DROP TABLE {schema}.{database}_roads");
            using var map = await host.Client.GetAsync(
                "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=roads&STYLES=&CRS=EPSG:3857&BBOX=0,0,10,10"
                    + "&WIDTH=8&HEIGHT=8&FORMAT=image/png",
                TestContext.Current.CancellationToken
            );

            await host.UntilWrittenAsync("42P01");
            var later = await host.UntilWrittenAsync(":7:3: ");

            AssertHas(later, $"42P01: relation \"{schema}.{Hidden}_roads\"");
            AssertReadable(later, $"Configuration: {path}:7:3: layers.roads: ");

            await using var refused = await StartAsync(document, connection, name, untilReady: false);
            path = refused.File.Replace(Key, $"{AccessKey.Prefix}{Hidden}");

            await refused.UntilWrittenAsync("Application is shutting down");
            // The error stream is a pipe of its own, so its line can arrive later.
            AssertReadable(await refused.UntilWrittenAsync(":7:3: "), $"\n{path}:7:3: layers.roads: ");

            void AssertReadable(string output, string line)
            {
                AssertHas(output, line);
                AssertHas(output, OfClient(path));
                Assert.DoesNotContain($"{database}_roads", output, StringComparison.Ordinal);
                Assert.DoesNotContain(Key[AccessKey.Prefix.Length..], output, StringComparison.Ordinal);
            }
        }
        finally
        {
            await RunAsync($"DROP SCHEMA {schema} CASCADE");
        }
    }
}
