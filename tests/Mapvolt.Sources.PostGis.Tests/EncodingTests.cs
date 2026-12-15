using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The encoding of the connection is ours. With another one the database takes the bytes of a value for other letters:
/// then a filter with "not equal" lets through the row that it should hide.
/// </summary>
public sealed class EncodingTests
{
    private const string Table = "reader_tests.encodings";

    private static readonly LayerDefinition _layer = Layers.Layer(
        Table,
        key: ["id"],
        filter: new Compare("görünüm", CompareOperator.NotEqual, "gizlü")
    );

    [Theory]
    [InlineData("Client Encoding=LATIN1")]
    [InlineData("Client Encoding=SQL_ASCII")]
    [InlineData("Encoding=iso-8859-1")]
    [InlineData("Encoding=iso-8859-1;Client Encoding=LATIN1")]
    [InlineData("Options=-c client_encoding=LATIN1")]
    public async Task The_encoding_of_the_connection_text_changes_no_answer(string setting)
    {
        await CreateAsync();
        await CheckAsync($"{TestDatabase.ConnectionString()};{setting}");
    }

    /// <summary>
    /// Only around the reader: the connection of the tests would read them too. The tests of this assembly run one
    /// after the other, so no other test sees them.
    /// </summary>
    [Fact]
    public async Task The_variables_of_the_environment_change_no_answer()
    {
        await CreateAsync();
        string[] names = ["PGCLIENTENCODING", "PGOPTIONS"];
        var before = names.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            Environment.SetEnvironmentVariable("PGCLIENTENCODING", "LATIN1");
            Environment.SetEnvironmentVariable("PGOPTIONS", "-c client_encoding=LATIN1");
            await CheckAsync(TestDatabase.ConnectionString());
        }
        finally
        {
            for (var i = 0; i < names.Length; i++)
            {
                Environment.SetEnvironmentVariable(names[i], before[i]);
            }
        }
    }

    private static async Task CreateAsync()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Table};
            CREATE TABLE {Table} (id int PRIMARY KEY, görünüm text, geom geometry(Point, 3857));
            INSERT INTO {Table} VALUES (1, 'açık ğ', 'SRID=3857;POINT(1 1)'), (2, 'gizlü', 'SRID=3857;POINT(2 2)');
            """
        );
    }

    private static async Task CheckAsync(string connection)
    {
        await using var sources = ReaderDatabase.Sources(connection: connection);
        var source = sources.Get("city");
        var ct = TestContext.Current.CancellationToken;
        var facts = await source.InspectAsync(_layer, ct);

        var map = await Layers.ReadAsync(source, [Layers.Query(_layer, facts, Layers.Everything)], ct: ct);
        var page = await Features.ReadAsync(source, Features.Page(_layer, facts, ["görünüm"]));
        var count = await Features.ReadAsync(source, Features.Count(_layer, facts));

        Assert.Equal([1L], map.Ids());
        Assert.Equal(["1", "açık ğ"], Assert.Single(page.Rows).Values);
        Assert.Equal("1", count.Rows[0].Values[0]);
    }

    /// <summary>PGCLIENTENCODING counts only where the settings say nothing, so they always say it.</summary>
    [Theory]
    [InlineData("Host=db")]
    [InlineData("Host=db;Client Encoding=LATIN1;Encoding=iso-8859-1")]
    public void The_settings_always_name_the_encoding(string text)
    {
        var city = new SourceDefinition("city", "env:CITY_DB", GeometryEncoding.Twkb, 1.1);
        var settings = new NpgsqlConnectionStringBuilder(
            Database.Settings(text, city, new PostGisLimits()).ConnectionString
        );

        Assert.Equal("UTF8", settings.ClientEncoding);
        Assert.Equal("UTF8", settings.Encoding);
    }
}
