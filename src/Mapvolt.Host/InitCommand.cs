using System.Data.Common;
using System.Runtime.InteropServices;
using System.Text;
using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Projection;
using Mapvolt.Sources.PostGis;
using Npgsql;

namespace Mapvolt.Host;

/// <summary>What the command line asks of <c>init</c>. <c>Source</c> is a reference, never a connection.</summary>
internal sealed record InitOptions(string Source, string? Schema, string? Output);

/// <summary>
/// The command <c>init</c>: it surveys a database and writes a draft of the configuration document to a new file or to
/// <c>draft</c>. Everything else goes to <c>error</c>. Exit code 0: a draft with layers, 2: a draft without, 1: nothing
/// was written, or only a part to <c>draft</c>.
/// </summary>
internal static class InitCommand
{
    private const string AsBug = "This is a bug: please report it at https://github.com/ctnkyrd/mapvolt/issues.";

    private const string ByHand =
        "init cannot draft this schema: write the layers you need into the document by hand. A layer needs only source and table.";

    internal static async Task<int> RunAsync(
        InitOptions options,
        Stream draft,
        TextWriter error,
        TimeProvider time,
        Func<
            SourceDefinition,
            Func<string, string?>,
            IProjection,
            SurveyOptions,
            Action<int, int>?,
            CancellationToken,
            Task<Survey>
        > survey
    )
    {
        error = TextWriter.Synchronized(error); // the progress writes from another thread
        var isWritten = false;
        try
        {
            if (options.Output is { } planned && Unusable(planned) is { } refusal)
            {
                Say(error, refusal);
                return 1;
            }

            var connection = ConnectionReference.Resolve(options.Source);
            var name = Draft.SourceName(options.Source);
            // The source as the server will read it from the draft, with the defaults of the document.
            var source = new SourceDefinition(name, options.Source, GeometryEncoding.Twkb, RandomPageCost: 1.1);
            Survey found;
            try
            {
                await using var progress = new Progress(error, time, options.Schema);
                // Nothing is written before the end, so Ctrl+C needs no token: it may end the program at once.
                found = await survey(
                    source,
                    _ => connection,
                    new ClosedFormProjection(),
                    new SurveyOptions(options.Schema),
                    progress.Tell,
                    CancellationToken.None
                );
            }
            catch (SurveyException why)
            {
                Say(error, Stopped(why, options, connection));
                return 1;
            }

            if (found.WideRights)
            {
                Say(
                    error,
                    "The user of the connection has rights that a reader does not need (BYPASSRLS, pg_read_all_data or pg_maintain). With BYPASSRLS or pg_read_all_data, closed tables and rows can end up in public layers. A view that somebody else made can also read them during init and pass them on. Better use a user with SELECT on only what may be public."
                );
            }

            var words = DraftWords.Of(found, options.Schema, options.Source);
            string? text;
            try
            {
                text = Draft.Write(options.Source, words.Header, words.Layers, words.LeftOut);
            }
            catch (Exception bug)
            {
                Say(
                    error,
                    $"The draft that init made is not valid. The error is of the type {bug.GetType().Name}. Nothing was written. {AsBug}"
                );
                return 1;
            }

            var failure =
                text is null ? TooLarge(options.Schema)
                : options.Output is { } file ? await SaveAsync(file, Encoding.UTF8.GetBytes(text))
                : await SendAsync(draft, Encoding.UTF8.GetBytes(text));
            if (failure is not null)
            {
                Say(error, failure);
                return 1;
            }

            isWritten = true;
            Report(error, options, found, words);
            return words.Layers.IsEmpty ? 2 : 0;
        }
        catch (Exception bug) // its message and its trace can hold a value of the connection
        {
            var (after, then) = isWritten
                ? (" after it wrote the draft", "Read the draft before you use it.")
                : ("", "Nothing was written.");
            try
            {
                Say(
                    error,
                    $"init stopped on an unexpected error{after}. The error is of the type {bug.GetType().Name}. {then} {AsBug}"
                );
            }
            catch (Exception) { } // the error stream is gone, so only the exit code is left
            return 1;
        }
    }

    /// <summary>One message. Each line is made safe as a whole, so no name in it can start a line of its own.</summary>
    private static void Say(TextWriter error, params string[] lines)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            error.WriteLine((i == 0 ? "mapvolt: " : "") + Draft.Visible(KeyMask.Of(lines[i])));
        }
    }

    private static void Report(TextWriter error, InitOptions options, Survey found, DraftWords words)
    {
        var (layers, total, schema) = (words.Layers.Length, found.Tables.Length, options.Schema);
        var partitions = DraftWords.PartitionLine(found.Partitions) is { } line ? $" {line}" : "";
        var (left, reasons) = (total - layers, string.Join(", ", words.Reasons));
        var has = $"The draft has {DraftWords.Counted(layers, "layer")}.";
        Say(
            error,
            (layers, total) switch
            {
                (> 0, _) when left == 0 => $"{has} No table is left out.",
                (> 0, _) =>
                    $"{has} {DraftWords.Counted(left, "table")} {(left == 1 ? "is" : "are")} left out, with the reason at the end of the draft: {reasons}.",
                (_, 0) when schema is null =>
                    $"The draft has no layers: no table or view has a geometry or geography column.{partitions} Check that {options.Source} names the right database.",
                (_, 0) =>
                    $"The draft has no layers: no table or view in schema \"{schema}\" has a geometry or geography column.{partitions} Check the name of the schema.",
                (_, 1) =>
                    $"The draft has no layers: the only table with a geometry or geography column did not become a layer ({reasons}). The end of the draft says why.",
                _ =>
                    $"The draft has no layers: none of the {total:N0} tables with a geometry or geography column became a layer ({reasons}). The end of the draft says why.",
            }
        );
        if (layers > 0)
        {
            Say(error, NextSteps(options));
        }
        else if (options.Output is { } file)
        {
            Say(error, $"Wrote {file}. It has no layers: read the comments in it for what to do.");
        }

        if (words.NotChecked is var late and > 0)
        {
            var next = schema is null ? "with --schema for one schema at a time" : "add them under layers by hand";
            Say(
                error,
                $"{DraftWords.Counted(late, "table")} {(late == 1 ? "was" : "were")} not checked in time, so the draft is not complete. Run mapvolt init again when the database is less busy, into a new file, or {next}."
            );
        }
    }

    /// <summary>What to do with a draft that has layers: here, or with a program in a container.</summary>
    private static string NextSteps(InitOptions options)
    {
        const string Public = "Without clients every layer in it is public, so read it first.";
        var (program, source, file) = (new ProgramName(), options.Source, options.Output);
        if (ProgramName.IsInContainer)
        {
            return file is null
                ? $"The draft went to standard output. {Public} For a running container with a data directory, run {program.Of("plan -")} < mapvolt.yaml, with your file in place of mapvolt.yaml: if the server can use the file, plan prints the command that applies it. The container needs {source} too. Or mount the file and start a container with serve --config."
                : $"Wrote {file} in the container. {Public} If its folder is not mounted, run init again without --output and send the output to a file on your machine.";
        }

        var (wrote, serve, plan) = file is null
            ? (
                "The draft went to standard output.",
                $"{program.Of("serve --config")} with the file that holds it",
                $"{program.Of("plan")} with that file"
            )
            : (
                $"Wrote {file}.",
                program.Of($"serve --config {ProgramName.Quoted(file)}"),
                program.Of($"plan {ProgramName.Quoted(file)}")
            );
        return $"{wrote} {Public} Then run {serve}. For a server that runs from a data directory, run {plan}: if the server can use the file, plan prints the command that applies it. The server reads {source} itself, so the server needs it too. If it was started with --data-dir or MAPVOLT_DATA_DIR, give plan the same folder with --data-dir.";
    }

    private static string[] Stopped(SurveyException why, InitOptions options, string? connection)
    {
        var (reference, schema) = (options.Source, options.Schema);
        if (why.Reason == SurveyStop.PowerfulUser)
        {
            return TooPowerful(reference, schema);
        }

        string TooMany(string most) =>
            schema is null
                ? $"This database has more than {most}, the most that init reads. Nothing was written. Name one schema with --schema."
                : $"The schema \"{schema}\" has more than {most}, the most that init reads. Nothing was written. {ByHand}";

        var message = why.Reason switch
        {
            SurveyStop.NoValue when reference.StartsWith("env:", StringComparison.Ordinal) =>
                $"{reference} has no value. Set it first, with the quotes: export {reference[4..]}=\"Host=...;Port=5432;Database=...;Username=...;Password=...\"",
            SurveyStop.NoValue =>
                $"{reference} cannot be used. The file must exist, hold the connection text, have at most 64 KB, and be readable for this user.",
            SurveyStop.NotAConnection =>
                $"The value of {reference} is not a connection. It is not shown, because it may hold a password. Write Host=...;Port=5432;Database=...;Username=...;Password=... An address with :// is not supported.",
            SurveyStop.LoginRefused =>
                $"The database refused the login of {reference}. Check Username and Password, and that this machine may connect (pg_hba.conf).",
            SurveyStop.NoDatabase =>
                $"PostgreSQL has no database with the name given in {reference}. Check Database=; capital letters count.",
            SurveyStop.NoAnswer =>
                $"No connection to the database. Check Host and Port in {reference}, and that PostgreSQL runs there. In a container, localhost is the container itself.",
            SurveyStop.Pooler =>
                $"The database did not accept the settings of init, such as its time limit. This happens behind a connection pooler like PgBouncer. Connect to PostgreSQL directly: change Host and Port in {reference}.",
            SurveyStop.TooManyConnections =>
                "The database accepts no more connections. init uses up to 4. Try again when fewer are in use.",
            SurveyStop.ListingTooSlow =>
                "The database needed more than 10 s to list its tables. Try again when it is less busy.",
            SurveyStop.ListingFailed =>
                $"The database reported error {(why.InnerException as DbException)?.SqlState} while init asked for its tables. The PostgreSQL log has the message.",
            SurveyStop.ConnectionLost =>
                $"The connection of {reference} was lost after {why.Done:N0} of {DraftWords.Counted(why.Total, "table")}. Nothing was written. Run mapvolt init again.",
            SurveyStop.NoSchema =>
                $"This database has no schema \"{schema}\". Check the spelling; capital letters count.",
            SurveyStop.NoPostGis =>
                $"This database has no PostGIS: the type geometry does not exist. Check Database= in {reference}. If it is the right database, run CREATE EXTENSION postgis in it.",
            SurveyStop.TooManyTables => TooMany("5,000 tables with a geometry or geography column"),
            SurveyStop.TooManyColumns => TooMany("20,000 geometry and geography columns"),
            _ => $"The connection of {reference} failed.",
        };
        var fromConnecting =
            why.Reason
            is SurveyStop.LoginRefused
                or SurveyStop.NoDatabase
                or SurveyStop.NoAnswer
                or SurveyStop.TooManyConnections
                or SurveyStop.ConnectionLost
                or SurveyStop.ConnectionFailed;
        return fromConnecting && why.InnerException is { } cause
            ? [message, Cause(cause, reference, connection)]
            : [message];
    }

    /// <summary>Only the driver is quoted, by the rules of the log for a message that others wrote.</summary>
    private static string Cause(Exception cause, string reference, string? connection)
    {
        if (cause is not DbException)
        {
            return $"The error is of the type {cause.GetType().Name}. Its message is not shown. Check the settings in {reference}, for example the certificate files.";
        }

        // A function that runs at the login can raise this code with any text, so the message stays out.
        if (cause is PostgresException { SqlState: PostgresErrorCodes.InvalidParameterValue })
        {
            return $"PostgreSQL reported error 22023. Often a setting of the connection is wrong: check Options and Timezone in {reference}. The PostgreSQL log has the message.";
        }

        using var log = new LineLoggerProvider(new Secrets(connection is null ? [] : [connection]), TextWriter.Null);
        return $"The driver says: {log.Message(cause)}";
    }

    /// <summary>The lines after the first have no prefix, so that the SQL can be pasted.</summary>
    private static string[] TooPowerful(string reference, string? schema)
    {
        // Nobody could see what is granted on a schema whose name has a hidden sign.
        var shown = schema is null || Draft.Visible(schema) != schema ? "<schema>" : PostGisSurvey.Quote(schema);
        return
        [
            $"The user of {reference} has too many rights for init, so no table was read and nothing was written.",
            "It is, or is a member of, a superuser, a role with REPLICATION, or a role that can run programs or read or write files on the database server.",
            "init reads the views it finds, and a view runs code of whoever made it, with the rights of this user.",
            "Make a user that can only read what may be public. In psql, as the administrator:",
            "  CREATE ROLE reader LOGIN;",
            @"  \password reader",
            "Grant only what may be public: init makes a public layer of each table that you grant. For each such table:",
            $"  GRANT USAGE ON SCHEMA {shown} TO reader;",
            $"  GRANT SELECT ON {shown}.<table> TO reader;",
            "If PostGIS is not in the schema public, also run GRANT USAGE ON SCHEMA for its schema.",
            $"Then change Username and Password in {reference} and run mapvolt init again.",
        ];
    }

    private static string TooLarge(string? schema) =>
        schema is null
            ? "The draft would be larger than 4 MB, which the server does not read. Nothing was written. Name one schema with --schema."
            : $"The draft of the schema \"{schema}\" would be larger than 4 MB, which the server does not read. Nothing was written. {ByHand}";

    /// <summary>Also a link that leads nowhere is there.</summary>
    private static bool IsThere(string path) => Path.Exists(path) || new FileInfo(path).LinkTarget is not null;

    private static string Exists(string file) =>
        $"{file} already exists, and init never replaces a file. Name another one with --output, or move the old one away.";

    private static string CannotWrite(string file) =>
        $"init cannot write {file}. Check that the folder exists and that this user may write there.";

    /// <summary>
    /// What can be told before the database is asked, which can take minutes. Opening the file decides again.
    /// </summary>
    private static string? Unusable(string path) =>
        IsThere(path) ? Exists(path)
        : Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(path))) ? null
        : CannotWrite(path);

    /// <summary>
    /// A new file that only its owner can read. Null: it is written. Else the message, and nothing of the file is left,
    /// also when the program is stopped meanwhile.
    /// </summary>
    private static async Task<string?> SaveAsync(string path, byte[] draft)
    {
        const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var isMade = false;
        void Remove(PosixSignalContext signal)
        {
            if (Volatile.Read(ref isMade))
            {
                File.Delete(path); // the signal then ends the program
            }
        }

        using var interrupted = PosixSignalRegistration.Create(PosixSignal.SIGINT, Remove);
        using var terminated = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Remove);
        using var hungUp = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Remove);
        try
        {
            // CreateNew never follows a link. No buffer, so closing writes nothing that could fail a second time.
            var how = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                BufferSize = 0,
            };
            if (!OperatingSystem.IsWindows())
            {
                how.UnixCreateMode = OwnerOnly;
            }

            await using var file = new FileStream(path, how);
            Volatile.Write(ref isMade, true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(file.SafeFileHandle, OwnerOnly); // the umask may have taken a right of the owner
            }

            await file.WriteAsync(draft);
            return null;
        }
        catch (Exception) // .NET does not report every failed write with an IOException
        {
            if (!isMade)
            {
                return IsThere(path) ? Exists(path) : CannotWrite(path);
            }

            try
            {
                File.Delete(path);
            }
            catch (Exception) { } // the message asks to delete what is still there
            return $"init could not finish writing {path}. Check the free space on that disk, delete the file if it is still there, and run mapvolt init again.";
        }
    }

    private static async Task<string?> SendAsync(Stream output, byte[] draft)
    {
        try
        {
            await output.WriteAsync(draft);
            await output.FlushAsync();
            return null;
        }
        catch (Exception)
        {
            return "The draft could not be written to standard output, so it is missing or incomplete. Do not use what arrived. Free space or check the program that reads the output, or write a new file with --output <file>.";
        }
    }

    /// <summary>Says what was found when the tables are listed, then every 5 s how far the checks are.</summary>
    private sealed class Progress(TextWriter error, TimeProvider time, string? schema) : IAsyncDisposable
    {
        private static readonly TimeSpan _between = TimeSpan.FromSeconds(5);

        private readonly CancellationTokenSource _end = new();
        private Task _telling = Task.CompletedTask;
        private int _done;

        /// <summary>Called by the survey, one call at a time: first with 0, then after each table.</summary>
        public void Tell(int done, int total)
        {
            Volatile.Write(ref _done, done);
            if (done > 0)
            {
                return;
            }

            var within = schema is null ? "" : $" in schema \"{schema}\"";
            const string Has = "with a geometry or geography column.";
            const string AsServe = "as the server does at its start. init only sends reads.";
            Say(
                error,
                total switch
                {
                    0 => $"Found no table or view{within} {Has}",
                    1 => $"Found 1 table or view{within} {Has} Checking it {AsServe}",
                    _ => $"Found {total:N0} tables and views{within} {Has} Checking them {AsServe}",
                }
            );
            if (total > 0)
            {
                _telling = TellEveryAsync(total);
            }
        }

        private async Task TellEveryAsync(int total)
        {
            while (true)
            {
                await Task.Delay(_between, time, _end.Token);
                Say(error, $"{Volatile.Read(ref _done):N0} of {total:N0} checked.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _end.CancelAsync();
            await _telling.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _end.Dispose();
        }
    }
}
