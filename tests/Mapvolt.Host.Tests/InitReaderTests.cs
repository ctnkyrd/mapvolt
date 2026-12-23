using System.Text;
using System.Text.RegularExpressions;
using Mapvolt.Config;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Host.Tests;

/// <summary>
/// From a database to a server that answers, with the built program and a user who may only read. That user is a role
/// of the whole database server, so it is made only on the server of CI, which is thrown away.
/// </summary>
[Trait("Package", "Draft")]
public sealed partial class InitReaderTests : IAsyncLifetime
{
    private const string Schema = "init_tests";
    private const string Reader = "mapvolt_init_tests_reader";
    private const string Drop = $"""
        SET client_min_messages = warning;
        DROP SCHEMA IF EXISTS {Schema} CASCADE;
        DO $$ BEGIN IF EXISTS (SELECT FROM pg_roles WHERE rolname = '{Reader}') THEN DROP OWNED BY {Reader}; END IF; END $$;
        DROP ROLE IF EXISTS {Reader};
        """;

    private readonly string _folder = Directory.CreateTempSubdirectory("mapvolt-init-reader-").FullName;
    private string _connection = "";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Output => Path.Combine(_folder, "draft.yaml");

    public async ValueTask InitializeAsync()
    {
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true",
            "This test creates a role, so it runs only on the database server of CI."
        );
        var password = Guid.NewGuid().ToString("N");
        await SqlAsync(
            $"""
            {Drop}
            CREATE ROLE {Reader} LOGIN PASSWORD '{password}';
            CREATE SCHEMA {Schema};
            GRANT USAGE ON SCHEMA {Schema} TO {Reader};
            """
        );
        var text = new NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString())
        {
            Username = Reader,
            Password = password,
        };
        _connection = text.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        Directory.Delete(_folder, recursive: true);
        if (_connection.Length > 0)
        {
            await SqlAsync(Drop);
        }
    }

    /// <summary>As the owner of the tables. A name without a schema lies in <see cref="Schema"/>.</summary>
    private static async Task SqlAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(TestDatabase.ConnectionString() + ";Pooling=false");
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand($"SET search_path = {Schema}, public; {sql}", connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<InitProgram.Run> RunAsync(params string[] more)
    {
        var run = await InitProgram.RunAsync(_connection, ["init", "--source", InitProgram.Reference, .. more]);
        var password = new NpgsqlConnectionStringBuilder(_connection).Password!;
        Assert.DoesNotContain(password, run.Error + Encoding.UTF8.GetString(run.Draft), StringComparison.Ordinal);
        Assert.DoesNotContain(Reader, run.Error + Encoding.UTF8.GetString(run.Draft), StringComparison.Ordinal);
        return run;
    }

    private Task<HostProcess> ServeAsync(string draft) =>
        HostProcess.StartAsync(draft, new Dictionary<string, string> { ["CITY_DB"] = _connection });

    /// <summary>The map of each layer has something at the place of the shapes, and WFS gives its one row.</summary>
    private static async Task AnswersAsync(HostProcess server, params string[] layers)
    {
        foreach (var layer in layers)
        {
            var map =
                $"/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS={layer}&STYLES=&CRS=EPSG:3857&WIDTH=64&HEIGHT=64&FORMAT=image/png&BBOX=";
            var drawn = await server.Client.GetByteArrayAsync(map + "3300000,4800000,3400000,4900000", Ct);
            var empty = await server.Client.GetByteArrayAsync(map + "0,0,100000,100000", Ct);
            Assert.False(drawn.AsSpan().SequenceEqual(empty), $"{layer} is not on the map.");
            var rows = await server.Client.GetStringAsync(
                $"/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES={layer}",
                Ct
            );
            Assert.Contains("numberReturned=\"1\"", rows, StringComparison.Ordinal);
        }
    }

    // One shape around 30 east, 40 north, in each system.
    private const string Area = "ST_MakeEnvelope(29.8, 39.8, 30.2, 40.2, 4326)";

    [Fact]
    public async Task A_draft_becomes_a_server_with_maps_and_features()
    {
        await SqlAsync(
            $"""
            CREATE TABLE "İlçe Sınırı" (id int PRIMARY KEY, "adı" text, geom geometry(Polygon, 4326));
            INSERT INTO "İlçe Sınırı" VALUES (1, 'Çankaya', {Area});
            CREATE TABLE roads (id int PRIMARY KEY, geom geometry(LineString, 3857));
            INSERT INTO roads VALUES (1, ST_Transform(ST_Boundary({Area}), 3857));
            GRANT SELECT ON ALL TABLES IN SCHEMA {Schema} TO {Reader};
            CREATE TABLE closed (id int PRIMARY KEY, geom geometry(Point, 3857));
            """
        );

        var run = await RunAsync("--schema", Schema, "--output", Output);

        string[] expected =
        [
            $"Found 3 tables and views in schema \"{Schema}\" with a geometry or geography column. Checking them as the server does at its start. init only sends reads.",
            "The draft has 2 layers. 1 table is left out, with the reason at the end of the draft: 1 that the user of the connection may not read.",
            InitRig.NextSteps(InitProgram.Reference, Output),
        ];
        Assert.Equal(expected.Select(l => $"mapvolt: {l}"), run.Lines);
        Assert.Equal((0, 0), (run.Code, run.Draft.Length));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Output));
        }
        var bytes = await File.ReadAllBytesAsync(Output, Ct);
        Assert.Contains(
            $"#   GRANT SELECT ON \"{Schema}\".\"closed\" TO <user>;\n",
            Encoding.UTF8.GetString(bytes),
            StringComparison.Ordinal
        );

        Assert.Equal(1, (await RunAsync("--schema", Schema, "--output", Output)).Code); // never over a file
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Output, Ct));
        Assert.Equal(bytes, (await RunAsync("--schema", Schema)).Draft); // the same text, in UTF-8

        await using var server = await ServeAsync(Encoding.UTF8.GetString(bytes));
        await AnswersAsync(server, $"{Schema}_Ilce_Siniri", $"{Schema}_roads");
    }

    /// <summary>There the file is not on the machine of the user, and a command gets a file of that machine as input.</summary>
    [Fact]
    public async Task In_a_container_the_next_steps_are_for_the_machine_outside()
    {
        await SqlAsync(
            $"CREATE TABLE a (id int PRIMARY KEY, geom geometry(Point, 3857)); GRANT SELECT ON a TO {Reader};"
        );
        string[] args = ["init", "--source", InitProgram.Reference, "--schema", Schema];
        const string Public = "Without clients every layer in it is public, so read it first.";

        using var toOutput = InitProgram.Start(_connection, InContainer.Shell + "; ", args);
        var output = await InitProgram.EndAsync(toOutput);
        using var toFile = InitProgram.Start(_connection, InContainer.Shell + "; ", [.. args, "--output", Output]);
        var file = await InitProgram.EndAsync(toFile);

        Assert.Equal((0, 0, 0), (output.Code, file.Code, file.Draft.Length));
        Assert.Equal(output.Draft, await File.ReadAllBytesAsync(Output, Ct));
        Assert.Equal(
            $"mapvolt: The draft went to standard output. {Public} For a running container with a data directory, run "
                + $"docker exec -i <container> dotnet {InContainer.Library} plan - < mapvolt.yaml, with your file in place "
                + "of mapvolt.yaml: if the server can use the file, plan prints the command that applies it. The container "
                + "needs env:CITY_DB too. Or mount the file and start a container with serve --config.",
            output.Lines[^1]
        );
        Assert.Equal(
            $"mapvolt: Wrote {Output} in the container. {Public} If its folder is not mounted, run init again without "
                + "--output and send the output to a file on your machine.",
            file.Lines[^1]
        );
    }

    [GeneratedRegex("<[a-z]+>")]
    private static partial Regex Placeholder();

    /// <summary>
    /// The three statements of each recipe, with the placeholders filled in and nothing else changed. A function with the
    /// name of that of PostGIS stands first in the search path, as somebody could plant it.
    /// </summary>
    [Fact]
    public async Task The_statements_of_the_draft_make_the_layers_that_they_promise()
    {
        await SqlAsync(
            $"""
            CREATE TABLE parcels (id int PRIMARY KEY, name text, geom geometry(Polygon, 2046));
            INSERT INTO parcels VALUES (1, 'a', ST_Transform({Area}, 2046));
            CREATE TABLE tracks (id int PRIMARY KEY, name text, geom geography(Polygon, 4326));
            INSERT INTO tracks VALUES (1, 'b', {Area}::geography);
            GRANT SELECT ON ALL TABLES IN SCHEMA {Schema} TO {Reader};
            CREATE FUNCTION {Schema}.st_transform(geometry, integer) RETURNS geometry LANGUAGE plpgsql IMMUTABLE
                AS $$ BEGIN RAISE EXCEPTION 'planted'; END $$;
            """
        );
        var first = await RunAsync("--schema", Schema);
        Assert.Equal(2, first.Code); // no layers, and a server that starts
        await using (var empty = await ServeAsync(Encoding.UTF8.GetString(first.Draft)))
        {
            Assert.Contains(
                "The configuration document has no layers.",
                await empty.Client.GetStringAsync("/", Ct),
                StringComparison.Ordinal
            );
        }

        string[] statements =
        [
            .. Encoding
                .UTF8.GetString(first.Draft)
                .Split('\n')
                .Where(l =>
                    l.StartsWith("#   CREATE ", StringComparison.Ordinal)
                    || l.StartsWith("#   GRANT ", StringComparison.Ordinal)
                ),
        ];
        Assert.Equal(6, statements.Length);
        for (var i = 0; i < statements.Length; i++)
        {
            var table = i < 3 ? "parcels" : "tracks"; // another SRID stands before geography
            var sql = Placeholder()
                .Replace(statements[i][4..], found =>
                    found.Value switch
                    {
                        "<table>" => $"\"{Schema}\".\"{table}\"",
                        "<geometry>" or "<geography>" => "\"geom\"",
                        "<schema>" => Schema,
                        "<view>" => $"{table}_view",
                        "<index>" => $"{table}_index",
                        "<key>" => "id",
                        "<columns>" => "name",
                        "<user>" => Reader,
                        _ => found.Value, // not filled in, so it fails
                    }
                );
            await SqlAsync(sql);
        }

        var second = await RunAsync("--schema", Schema);

        Assert.Equal(0, second.Code);
        var draft = Encoding.UTF8.GetString(second.Draft);
        foreach (var table in new[] { "parcels", "tracks" })
        {
            // As the draft says: the key of a view is added by hand.
            var line = $"    table: \"{Schema}.{table}_view\"\n";
            Assert.Contains(line, draft, StringComparison.Ordinal);
            draft = draft.Replace(line, line + "    key: id\n", StringComparison.Ordinal);
        }
        await using var server = await ServeAsync(draft);
        await AnswersAsync(server, $"{Schema}_parcels_view", $"{Schema}_tracks_view");
    }

    /// <summary>What a shell can do to standard output and to new files.</summary>
    [Fact]
    public async Task The_draft_arrives_whole_or_the_exit_code_says_that_it_does_not()
    {
        await SqlAsync(
            $"CREATE TABLE roads (id int PRIMARY KEY, geom geometry(Point, 3857)); GRANT SELECT ON roads TO {Reader};"
        );
        string[] args = ["init", "--source", InitProgram.Reference, "--schema", Schema];
        var draft = (await RunAsync(args[3..])).Draft;

        // The shell waits for the end of its input, so the reader is gone before the program starts.
        using var alone = InitProgram.Start(_connection, "read line; ", args);
        var unread = await InitProgram.EndAsync(alone, read: false);
        Assert.Equal(1, unread.Code);
        Assert.Equal(2, unread.Lines.Length);
        Assert.StartsWith(
            "mapvolt: The draft could not be written to standard output, so it is missing or incomplete. ",
            unread.Lines[1],
            StringComparison.Ordinal
        );

        // Other programs write to the same file before and after it.
        var shared = Path.Combine(_folder, "shared.yaml");
        using var between = InitProgram.Start(
            _connection,
            $"exec > '{shared}'; echo '# before'; \"$0\" \"$@\"; code=$?; echo '# after'; exit $code; ",
            args
        );
        Assert.Equal(0, (await InitProgram.EndAsync(between)).Code);
        Assert.Equal($"# before\n{Encoding.UTF8.GetString(draft)}# after\n", await File.ReadAllTextAsync(shared, Ct));

        // The mode of a new file loses every right here, also those of its owner.
        using var closed = InitProgram.Start(
            _connection,
            "umask 777; exec \"$0\" \"$@\"; ",
            [.. args, "--output", Output]
        );
        Assert.Equal(0, (await InitProgram.EndAsync(closed)).Code);
        Assert.Equal(draft, await File.ReadAllBytesAsync(Output, Ct));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Output));
        }
    }

    // The program may not write a byte into a file, as on a full disk. On Linux .NET itself would need a file to start,
    // and does not with this variable.
    private const string Full = "export DOTNET_EnableWriteXorExecute=0; trap '' XFSZ; ulimit -f 0; ";

    [Fact]
    public async Task What_only_a_reader_gets_to_see()
    {
        await SqlAsync(
            $"CREATE TABLE roads (id int PRIMARY KEY, geom geometry(Point, 3857)); GRANT SELECT ON roads TO {Reader};"
        );

        var missing = await RunAsync("--schema", "Init_tests");
        Assert.Equal(
            (1, "mapvolt: This database has no schema \"Init_tests\". Check the spelling; capital letters count.\n"),
            (missing.Code, missing.Error)
        );

        using var process = InitProgram.Start(
            _connection,
            Full,
            "init",
            "--source",
            InitProgram.Reference,
            "--schema",
            Schema,
            "--output",
            Output
        );
        var full = await InitProgram.EndAsync(process);
        Assert.Equal(
            $"mapvolt: init could not finish writing {Output}. Check the free space on that disk, delete the file if it is still there, and run mapvolt init again.",
            full.Lines[^1]
        );
        Assert.Equal((1, 0), (full.Code, full.Draft.Length));
        Assert.False(File.Exists(Output));

        // Every PostgreSQL has this database, and nobody puts PostGIS into it.
        _connection = new NpgsqlConnectionStringBuilder(_connection) { Database = "postgres" }.ConnectionString;
        var without = await RunAsync();
        Assert.Equal(
            (
                1,
                "mapvolt: This database has no PostGIS: the type geometry does not exist. Check Database= in env:CITY_DB. If it is the right database, run CREATE EXTENSION postgis in it.\n"
            ),
            (without.Code, without.Error)
        );
    }
}
