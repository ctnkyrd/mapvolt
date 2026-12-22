using System.Security.Cryptography;
using Mapvolt.Sources.PostGis;
using Npgsql;
using static Mapvolt.Host.Tests.DraftWordsRig;
using static Mapvolt.Sources.PostGis.SurveyStop;

namespace Mapvolt.Host.Tests;

/// <summary>
/// Why <c>init</c> writes nothing. The database is played by the test. The driver puts names of the connection into
/// its messages, and whoever answers at the port chooses their text.
/// </summary>
[Trait("Package", "Draft")]
public sealed class InitErrorTests : IDisposable
{
    private const string Schema = "cad\"astre";
    private const string Many =
        " tables with a geometry or geography column, the most that init reads. Nothing was written. ";
    private const string ManyColumns =
        " geometry and geography columns, the most that init reads. Nothing was written. ";
    private const string OneSchema = "Name one schema with --schema.";
    private const string ByHand =
        "init cannot draft this schema: write the layers you need into the document by hand. A layer needs only source "
        + "and table.";

    private const string Bug =
        "Nothing was written. This is a bug: please report it at https://github.com/ctnkyrd/mapvolt/issues.";

    private readonly InitRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static PostgresException Refused(string state, string message) => new(message, "FATAL", "FATAL", state);

    /// <summary>Exit code 1, no draft and no file, and these lines.</summary>
    private async Task StopsAsync(string text, Func<Action<int, int>, Task<Survey>> survey, params string[] args)
    {
        var expected = $"mapvolt: {text}".Replace("{reference}", _rig.Reference, StringComparison.Ordinal).Split('\n');
        foreach (var more in new string[][] { [], ["--output", _rig.Output] })
        {
            var run = await _rig.RunAsync(survey, [.. args, .. more]);

            Assert.Equal(expected, run.Lines);
            Assert.Equal((1, 0), (run.Code, run.Draft.Length));
            Assert.False(File.Exists(_rig.Output));
        }
    }

    private Task StopsAsync(SurveyStop reason, string text, Exception? inner = null, string? schema = null) =>
        StopsAsync(
            text,
            _ => Task.FromException<Survey>(new SurveyException(reason, inner: inner)),
            schema is null ? [] : ["--schema", schema]
        );

    [Theory]
    [InlineData(
        NoValue,
        "{reference} cannot be used. The file must exist, hold the connection text, have at most 64 KB, and be readable for this user."
    )]
    [InlineData(
        NotAConnection,
        "The value of {reference} is not a connection. It is not shown, because it may hold a password. Write Host=...;Port=5432;Database=...;Username=...;Password=... A text that starts with postgresql:// is not supported."
    )]
    [InlineData(
        LoginRefused,
        "The database refused the login of {reference}. Check Username and Password, and that this machine may connect (pg_hba.conf)."
    )]
    [InlineData(
        NoDatabase,
        "PostgreSQL has no database with the name given in {reference}. Check Database=; capital letters count."
    )]
    [InlineData(
        NoAnswer,
        "No connection to the database. Check Host and Port in {reference}, and that PostgreSQL runs there. In a container, localhost is the container itself."
    )]
    [InlineData(
        Pooler,
        "The database did not accept the settings of init, such as its time limit. This happens behind a connection pooler like PgBouncer. Connect to PostgreSQL directly: change Host and Port in {reference}."
    )]
    [InlineData(
        TooManyConnections,
        "The database accepts no more connections. init uses up to 4. Try again when fewer are in use."
    )]
    [InlineData(
        ListingTooSlow,
        "The database needed more than 10 s to list its tables. Try again when it is less busy."
    )]
    [InlineData(ConnectionFailed, "The connection of {reference} failed.")]
    [InlineData(
        NoPostGis,
        "This database has no PostGIS: the type geometry does not exist. Check Database= in {reference}. If it is the right database, run CREATE EXTENSION postgis in it."
    )]
    public Task Each_reason_has_its_text(SurveyStop reason, string text) => StopsAsync(reason, text);

    [Fact]
    public async Task A_schema_is_named_as_it_was_typed_and_limits_say_what_to_do_next()
    {
        await StopsAsync(TooManyTables, "This database has more than 5,000" + Many + OneSchema);
        await StopsAsync(TooManyColumns, "This database has more than 20,000" + ManyColumns + OneSchema);
        const string Its = $"The schema \"{Schema}\" has more than ";
        await StopsAsync(TooManyTables, Its + "5,000" + Many + ByHand, schema: Schema);
        await StopsAsync(TooManyColumns, Its + "20,000" + ManyColumns + ByHand, schema: Schema);
        const string Missing = "This database has no schema \"{schema}\". Check the spelling; capital letters count.";
        await StopsAsync(NoSchema, Missing.Replace("{schema}", Schema), schema: Schema);
        await StopsAsync(NoSchema, Missing.Replace("{schema}", @"o\u202Esm\u001B[2J"), schema: "o\u202esm\u001b[2J");
        Assert.Equal("o\u202esm\u001b[2J", _rig.Asked!.Schema); // the database is asked for the real name
    }

    [Theory]
    [InlineData(null, "<schema>")]
    [InlineData("osm", "\"osm\"")]
    [InlineData(Schema, "\"cad\"\"astre\"")]
    [InlineData("o\u200bsm", "<schema>")] // nobody could see what is granted
    public Task A_user_with_too_many_rights_gets_the_way_to_another_one(string? schema, string shown) =>
        StopsAsync(
            PowerfulUser,
            $$"""
            The user of {reference} has too many rights for init, so no table was read and nothing was written.
            It is, or is a member of, a superuser, a role with REPLICATION, or a role that can run programs or read or write files on the database server.
            init reads the views it finds, and a view runs code of whoever made it, with the rights of this user.
            Make a user that can only read what may be public. In psql, as the administrator:
              CREATE ROLE reader LOGIN;
              \password reader
            Grant only what may be public: init makes a public layer of each table that you grant. For each such table:
              GRANT USAGE ON SCHEMA {{shown}} TO reader;
              GRANT SELECT ON {{shown}}.<table> TO reader;
            If PostGIS is not in the schema public, also run GRANT USAGE ON SCHEMA for its schema.
            Then change Username and Password in {reference} and run mapvolt init again.
            """,
            schema: schema
        );

    [Fact]
    public async Task The_driver_is_quoted_without_the_connection_and_only_where_it_helps()
    {
        const string Login =
            "The database refused the login of {reference}. Check Username and Password, and that this machine may connect (pg_hba.conf).";
        const string Says = "\nThe driver says: ";
        await StopsAsync(
            LoginRefused,
            Login + Says + "28P01: password authentication failed for user \"***\"",
            Refused("28P01", "password authentication failed for user \"hidden_reader\"")
        );
        await StopsAsync(
            NoDatabase,
            "PostgreSQL has no database with the name given in {reference}. Check Database=; capital letters count."
                + Says
                + "3D000: database \"***\" does not exist",
            Refused("3D000", "database \"hidden_city\" does not exist")
        );
        await StopsAsync(
            NoAnswer,
            "No connection to the database. Check Host and Port in {reference}, and that PostgreSQL runs there. In a container, localhost is the container itself."
                + Says
                + "Failed to connect to [address]",
            new NpgsqlException("Failed to connect to 10.20.30.40:5433")
        );
        await StopsAsync(
            TooManyConnections,
            "The database accepts no more connections. init uses up to 4. Try again when fewer are in use."
                + Says
                + "53300: too many clients",
            Refused("53300", "too many clients")
        );

        // A key loses more than the part that is also a value of the connection, and a sign shows its number.
        var error = new NpgsqlException(
            $"mvk1_{new string('a', 20)}hunter2{new string('b', 16)} \u001b[2J\u202e hunter2"
        );
        var run = await _rig.RunAsync(_ => throw new SurveyException(ConnectionFailed, inner: error));
        Assert.Matches(@"^The driver says: mvk1_\*+ \\u001B\[2J\\u202E \*{3}$", run.Lines[1]);

        await StopsAsync(
            ListingFailed,
            "The database reported error 42P01 while init asked for its tables. The PostgreSQL log has the message.",
            Refused("42P01", "hunter2")
        );
        await StopsAsync(
            ListingTooSlow,
            "The database needed more than 10 s to list its tables. Try again when it is less busy.",
            Refused("57014", "hunter2")
        );
    }

    /// <summary>A message with line ends must not look like another message of ours.</summary>
    [Fact]
    public async Task A_message_of_the_driver_stays_in_its_line()
    {
        var error = new NpgsqlException("a\nmapvolt: Wrote it\r\nb\u2028c");

        var run = await _rig.RunAsync(_ => throw new SurveyException(NoAnswer, inner: error));

        Assert.Equal(2, run.Lines.Length);
        Assert.StartsWith("The driver says: a", run.Lines[1], StringComparison.Ordinal);
    }

    /// <summary>Its message can hold any setting, for example the path of a certificate, so only its type is told.</summary>
    [Fact]
    public async Task An_error_that_is_not_of_the_driver_shows_its_type()
    {
        const string Type =
            "The error is of the type {type}. Its message is not shown. Check the settings in {reference}, for example "
            + "the certificate files.";
        Exception[] errors =
        [
            new CryptographicException("no key"),
            new IOException("no key"),
            new NotSupportedException(),
        ];
        foreach (var error in errors)
        {
            var type = "\n" + Type.Replace("{type}", error.GetType().Name, StringComparison.Ordinal);
            await StopsAsync(ConnectionFailed, "The connection of {reference} failed." + type, error);
        }

        // An error of the driver stays one, whatever caused it.
        var known = new NpgsqlException("Exception while connecting", errors[0]);
        const string Says = "\nThe driver says: Exception while connecting";
        await StopsAsync(ConnectionFailed, "The connection of {reference} failed." + Says, known);
    }

    [Theory]
    [InlineData(3, 10, "Found 10 tables and views", "Checking them", "3 of 10 tables")]
    [InlineData(1200, 5000, "Found 5,000 tables and views", "Checking them", "1,200 of 5,000 tables")]
    [InlineData(0, 1, "Found 1 table or view", "Checking it", "0 of 1 table")]
    public Task A_lost_connection_tells_how_far_it_came(
        int done,
        int total,
        string found,
        string checking,
        string lost
    ) =>
        StopsAsync(
            $"{found} with a geometry or geography column. {checking} as the server does at its start. init only sends reads.\n"
                + $"mapvolt: The connection of {{reference}} was lost after {lost}. Nothing was written. Run mapvolt init again.\n"
                + "The driver says: Broken pipe",
            tell =>
            {
                tell(0, total);
                throw new SurveyException(ConnectionLost, done, total, new NpgsqlException("Broken pipe"));
            }
        );

    [Fact]
    public async Task A_draft_that_the_server_cannot_read_is_not_written()
    {
        var text = new string('x', 1000);
        var large = new Survey([.. Enumerable.Range(0, 5000).Select(Table)], 0, false);
        SurveyedTable Table(int i) =>
            LeftOut(TableProblemKind.Other, "s", $"t{i}") with
            {
                Problem = new(TableProblemKind.Other, text),
            };
        const string TooLarge = " would be larger than 4 MB, which the server does not read. Nothing was written. ";
        await EndsAsync(large, "The draft" + TooLarge + OneSchema);
        await EndsAsync(large, $"The draft of the schema \"{Schema}\"" + TooLarge + ByHand, "--schema", Schema);

        // No survey gives this SRID, and no document can hold it.
        var wrong = new Survey([Layer("s", "a") with { SridFromRows = -1 }], 0, false);
        await EndsAsync(
            wrong,
            "The draft that init made is not valid. The error is of the type InvalidOperationException. " + Bug
        );

        async Task EndsAsync(Survey found, string expected, params string[] args)
        {
            var run = await _rig.RunAsync(found, ["--output", _rig.Output, .. args]);

            Assert.Equal((1, 0), (run.Code, run.Draft.Length));
            Assert.Equal($"mapvolt: {expected}", run.Lines[^1]);
            Assert.DoesNotContain(run.Lines, l => l.Contains("The draft has", StringComparison.Ordinal));
            Assert.False(File.Exists(_rig.Output));
        }
    }

    /// <summary>Whoever reads that the draft is not valid looks for the cause in the names. An error elsewhere is no such case.</summary>
    [Fact]
    public async Task Only_the_writer_can_say_that_the_draft_is_not_valid()
    {
        var neither = new Survey([Layer("s", "a") with { Facts = null }], 0, false);
        var error = Assert.ThrowsAny<Exception>(() => DraftWords.Of(neither, null, _rig.Reference));

        await StopsAsync(Unexpected(error), _ => Task.FromResult(neither));
    }

    private static string Unexpected(Exception error) =>
        $"init stopped on an unexpected error. The error is of the type {error.GetType().Name}. {Bug}";

    /// <summary>Its message and its trace can hold a value of the connection, so only its type is told.</summary>
    [Fact]
    public async Task An_unexpected_error_shows_only_its_type()
    {
        const string Found =
            "Found 3 tables and views with a geometry or geography column. Checking them as the server does at its start. "
            + "init only sends reads.\nmapvolt: ";
        Exception[] errors =
        [
            new InvalidOperationException("Password=hunter2", new NpgsqlException("hunter2")),
            new NpgsqlException("hunter2"),
            new OperationCanceledException("hunter2"),
        ];
        foreach (var error in errors)
        {
            await StopsAsync(Unexpected(error), _ => throw error);
            await StopsAsync(Found + Unexpected(error), tell =>
            {
                tell(0, 3);
                return Task.FromException<Survey>(error);
            });
        }
    }

    /// <summary>These values are words of our own texts and names of tables. Only a text of the driver loses them.</summary>
    [Fact]
    public async Task Values_of_the_connection_that_are_common_words_stay_in_our_texts()
    {
        using var rig = new InitRig("Host=localhost;Username=mapvolt;Password=hunter2;Database=osm");

        var lost = await rig.RunAsync(_ =>
            throw new SurveyException(ConnectionLost, 1, 2, Refused("57P01", "bye, mapvolt"))
        );
        Assert.EndsWith(
            "after 1 of 2 tables. Nothing was written. Run mapvolt init again.",
            lost.Lines[0],
            StringComparison.Ordinal
        );
        Assert.Equal("The driver says: 57P01: bye, ***", lost.Lines[1]);
        var good = await rig.RunAsync(new Survey([Layer("osm", "roads")], 0, false));
        Assert.Contains(
            "table: \"osm.roads\"",
            System.Text.Encoding.UTF8.GetString(good.Draft),
            StringComparison.Ordinal
        );
    }
}
