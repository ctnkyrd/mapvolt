using System.Globalization;
using System.Text;
using Mapvolt.Core;
using Npgsql;

namespace Mapvolt.Sources.PostGis;

/// <summary>The connections of one source, and the only place where messages of the driver are handled.</summary>
internal sealed class Database : IAsyncDisposable
{
    private const string GssKey = "GSS Encryption Mode";

    /// <summary>The longest line of PostgreSQL's context that goes into the log.</summary>
    private const int ContextLength = 200;

    /// <summary>
    /// The names of the start options that do not hold. <c>$1</c> is the deadline in ms as text. <c>jit</c> and
    /// <c>random_page_cost</c> are left out: they change speed, never a limit or a value. The search path is compared
    /// whole; of the others only the first part counts.
    /// </summary>
    internal const string SettingsCheck = """
        SELECT pg_catalog.string_agg(s.name, ', ' ORDER BY s.name) FROM pg_catalog.pg_settings s
        JOIN (VALUES ('statement_timeout', $1), ('default_transaction_read_only', 'on'), ('DateStyle', 'ISO'), ('IntervalStyle', 'iso_8601'), ('extra_float_digits', '1'), ('search_path', 'pg_catalog,pg_temp')) AS w (name, value) ON w.name OPERATOR(pg_catalog.=) s.name
        WHERE CASE WHEN w.name OPERATOR(pg_catalog.=) 'search_path' THEN s.setting ELSE pg_catalog.split_part(s.setting, ',', 1) END OPERATOR(pg_catalog.<>) w.value
        """;

    private readonly NpgsqlDataSource _connections;
    private readonly SemaphoreSlim _free;
    private readonly int _places;
    private readonly TimeSpan _deadline;
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _isClosed;

    public Database(SourceDefinition definition, Func<string, string?> resolve, PostGisLimits limits)
    {
        Name = definition.Name;
        _deadline = limits.Deadline;
        _places = limits.MaxConnections;
        _free = new SemaphoreSlim(_places, _places);
        var text = resolve(definition.Connection);
        if (string.IsNullOrWhiteSpace(text))
        {
            // A command such as plan is typed in another place than the one where the server was started.
            var isVariable = definition.Connection.StartsWith("env:", StringComparison.Ordinal);
            throw Wrong(definition, isVariable ? "has no value in the environment of the server" : "has no value");
        }

        try
        {
            var builder = new NpgsqlDataSourceBuilder(Settings(text, definition, limits).ConnectionString);
            builder.UsePhysicalConnectionInitializer(Check, CheckAsync);
            _connections = builder.Build();
        }
        catch (Exception error) when (error is ArgumentException or FormatException or InvalidOperationException)
        {
            // Without the original: its message can contain a part of the text.
            throw Wrong(definition, "cannot be read");
        }
    }

    public string Name { get; }

    /// <summary>The operator's connection text with our settings. Opens nothing.</summary>
    internal static NpgsqlConnectionStringBuilder Settings(
        string text,
        SourceDefinition definition,
        PostGisLimits limits
    )
    {
        var builder = new NpgsqlConnectionStringBuilder(text)
        {
            ApplicationName = "mapvolt",
            MaxPoolSize = limits.MaxConnections,
            MinPoolSize = 0,
            Timeout = Math.Clamp((int)Math.Ceiling(limits.Deadline.TotalSeconds), 1, 1024),
            // PostgreSQL and the caller's token end a query. This ends the wait for a server that went silent.
            CommandTimeout = (int)Math.Ceiling(limits.Deadline.TotalSeconds) + 5,
            MaxAutoPrepare = 0, // a kept plan does not know the box and may read the whole table
            Multiplexing = false,
            Enlist = false,
            IncludeErrorDetail = false,
            // The driver would keep the failed statement, with its values, on an exception that is logged.
            IncludeFailedBatchedCommand = false,
            PersistSecurityInfo = false,
            // Both ends must agree on UTF-8, or the database reads the letters of a value as others. Set here, it
            // also wins over PGCLIENTENCODING.
            ClientEncoding = "UTF8",
            Encoding = "UTF8",
            // A search path of the text would win over the start option. The reset between leases undoes a SET.
            SearchPath = null,
            NoResetOnClose = false,
        };
        if (!builder.Keys.Cast<string>().Contains(GssKey, StringComparer.OrdinalIgnoreCase))
        {
            // The driver would look for a Kerberos library that the container image does not have, and the runtime
            // would write a line about it to the error stream. Who needs GSS encryption asks for it in the text.
            builder.GssEncryptionMode = GssEncryptionMode.Disable;
        }

        builder.Options = string.Join(' ', new[] { builder.Options, StartOptions(definition, limits) }).Trim();
        return builder;
    }

    /// <summary>Waits for a connection. The caller disposes the lease, which gives the connection back.</summary>
    public async ValueTask<ConnectionLease> OpenAsync(CancellationToken ct)
    {
        if (!await _free.WaitAsync(_deadline, ct).ConfigureAwait(false))
        {
            throw new MapvoltException(
                ErrorKind.Busy,
                $"The server is busy: all connections to source {Name} are in use. Try again in a moment."
            );
        }

        try
        {
            return new ConnectionLease(await _connections.OpenConnectionAsync(ct).ConfigureAwait(false), this);
        }
        catch
        {
            GiveBack();
            throw;
        }
    }

    /// <summary>
    /// Whether the database still takes a connection: a new one, not of the pool. <c>Busy</c>: no place was free, which
    /// says nothing about the database.
    /// </summary>
    public async Task ProbeAsync(CancellationToken ct)
    {
        _connections.Clear();
        await using var lease = await OpenAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Our own text for an error of the driver. Its message can name the host, the user or the database, so it
    /// stays in <see cref="Exception.InnerException"/> and is for the log only. A statement that ran out of time is
    /// <c>Busy</c>: the database answered, so it must not count as down. The same holds in an inspection for an error
    /// that belongs to its table (see <see cref="IsOfTable"/>): the other tables of the source are still asked.
    /// </summary>
    /// <param name="purpose">Null: the inspection. It was the first to use the functions of PostGIS.</param>
    /// <param name="layerIsKnown">
    /// True if <paramref name="layer"/> is the layer of the statement that was refused. Only then can the error name
    /// the layer as stale.
    /// </param>
    public MapvoltException Translate(
        Exception error,
        string? layer,
        QueryPurpose? purpose = null,
        bool layerIsKnown = false
    )
    {
        // The compiler of snapshots compares this start with the names it knows, to put equal errors into one line.
        var where = layer is null ? $"Source {Name}" : $"Source {Name}, layer {layer}";
        var postgres = error as PostgresException;
        var inFunction = postgres is not null && IsInFunction(postgres);
        var noPostGis = postgres is not null && !inFunction && IsPostGisMissing(postgres, purpose);
        var text = postgres is null
            ? $"{where}: the database does not answer. Try again later."
            : postgres.SqlState switch
            {
                PostgresErrorCodes.QueryCanceled when purpose is null => string.Create(
                    CultureInfo.InvariantCulture,
                    $"{where}: the query on its table did not end within {_deadline.TotalSeconds:0.###} s (limits.deadline) when the server read it. Check the indexes of the table, or what the view does."
                ),
                PostgresErrorCodes.QueryCanceled => string.Create(
                    CultureInfo.InvariantCulture,
                    $"{where}: the query did not end within {_deadline.TotalSeconds:0.###} s. {Advice(purpose)}"
                ),
                // PgBouncer with its default settings refuses the start options.
                PostgresErrorCodes.ProtocolViolation => Pooler(where),
                // Every statement names the schema of PostGIS, so a right missing there refuses the read as well.
                PostgresErrorCodes.InsufficientPrivilege =>
                    $"{where}: the database does not let this server read the table. Ask the operator to grant SELECT "
                        + "on it, USAGE on its schema and USAGE on the schema that holds PostGIS.",
                PostgresErrorCodes.ProgramLimitExceeded => $"{where}: a row is larger than PostgreSQL can send, which "
                    + $"is about 1 GB. {AdviceForSize(purpose)}",
                _ when inFunction =>
                    $"{where}: a function that the table or view calls failed in the database. Ask the operator to "
                        + "check the log.",
                // At a read, a missing function is first taken as a column that has another type now (see StillMissing).
                PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedColumn => Changed(where),
                PostgresErrorCodes.UndefinedFunction when purpose is not null => Changed(where),
                _ when noPostGis => PostGisMissing(where),
                _ when purpose is null && IsOfTable(postgres) =>
                    $"{where}: the database reported error {postgres.SqlState} when the server read its table. The PostgreSQL log has the message.",
                PostgresErrorCodes.InvalidPassword
                or PostgresErrorCodes.InvalidAuthorizationSpecification
                or PostgresErrorCodes.InvalidCatalogName
                or PostgresErrorCodes.TooManyConnections
                or PostgresErrorCodes.CannotConnectNow
                or PostgresErrorCodes.AdminShutdown
                or PostgresErrorCodes.CrashShutdown =>
                    $"{where}: the database does not accept the connection. Try again later, or ask the operator.",
                _ => $"{where}: the database reported an error. The operator finds it in the log.",
            };
        var kind = postgres?.SqlState switch
        {
            PostgresErrorCodes.QueryCanceled => ErrorKind.Busy,
            PostgresErrorCodes.ProgramLimitExceeded => ErrorKind.LimitReached,
            _ when purpose is null && postgres is not null && !noPostGis && IsOfTable(postgres) => ErrorKind.Busy,
            _ => ErrorKind.SourceUnavailable,
        };
        var cause = inFunction ? new FunctionFailedException(FunctionAdvice(postgres!), postgres!) : error;
        return new MapvoltException(kind, text, cause)
        {
            StaleLayer = layerIsKnown && purpose is not null && NamesStale(error) ? layer : null,
        };
    }

    /// <summary>
    /// Whether an error of an inspection says something about its table only. PostgreSQL ends the session with FATAL or
    /// PANIC, and so it refuses a login; with ERROR it goes on. The code cannot tell: a view can raise each one, and a
    /// foreign server that is away gives 08001. <c>Severity</c> is a word in the language of the server.
    /// </summary>
    private static bool IsOfTable(PostgresException error) =>
        error.InvariantSeverity == "ERROR"
        && error.SqlState
            is not (
                // A pooler between us and the database can refuse a connection with ERROR, and PostgreSQL uses this
                // code for a broken exchange of messages. Neither is about a table.
                PostgresErrorCodes.ProtocolViolation
                // Before the table is known, a missing right is about the catalogs. Later it has a text of its own.
                or PostgresErrorCodes.InsufficientPrivilege
            );

    /// <summary>A function or type of PostGIS that our own statement names. It is missing for every table.</summary>
    private static bool IsPostGisMissing(PostgresException error, QueryPurpose? purpose) =>
        error.SqlState switch
        {
            PostgresErrorCodes.UndefinedFunction => purpose is null,
            PostgresErrorCodes.UndefinedObject => error.Position > 0,
            PostgresErrorCodes.InvalidSchemaName => purpose is null && error.Position > 0,
            _ => false,
        };

    /// <summary>
    /// A name that the database does not find inside a function that our statement called: no place in our statement,
    /// one in the body. Behind a foreign table both are 0 and the context holds the remote command. For 42P01 and
    /// 42704 that error is not told apart from a function that PL/pgSQL could not compile. The name may be a table, a
    /// column, a function or a type. A name that PL/pgSQL resolves when it compiles a function has no place in the
    /// body: it counts if the error has a line of context.
    /// </summary>
    internal static bool IsInFunction(PostgresException error) =>
        error
            is {
                SqlState: PostgresErrorCodes.UndefinedTable
                    or PostgresErrorCodes.UndefinedColumn
                    or PostgresErrorCodes.UndefinedObject
                    or PostgresErrorCodes.UndefinedFunction
                    or PostgresErrorCodes.InvalidSchemaName,
                Position: 0,
                InternalPosition: > 0,
            }
        || error
            is {
                SqlState: PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedObject,
                Position: 0,
                InternalPosition: 0,
            }
            && ContextLines(error).Length > 0;

    /// <summary>The lines of PostgreSQL's context that are not blank.</summary>
    private static string[] ContextLines(PostgresException error) =>
        (error.Where ?? "")
            .Split(["\r\n", "\r", "\n"], StringSplitOptions.None)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();

    /// <summary>
    /// The advice for the log, with the last line of PostgreSQL's context: the outermost frame, the function that our
    /// statement called. Inner frames can quote a body, which can hold a secret, so they are left out.
    /// </summary>
    private static string FunctionAdvice(PostgresException error)
    {
        const string InBody =
            "The database does not find a name in a function that a table or view of this layer calls. Most likely the "
            + "name has no schema: Mapvolt reads with the search path pg_catalog. Write the schema of each name in that "
            + "function, or give the function its own search path: ALTER FUNCTION ... SET search_path = ...";
        const string Outside =
            "The database does not find a table or type, and the error does not come from a query that Mapvolt wrote. It "
            + "comes from something that a table or view of this layer uses, such as a function or a foreign table. "
            + "PostgreSQL's context, at the end of this line, shows which. If it shows a command for a remote server, the "
            + "remote table of a foreign table is missing or has changed: check it on the remote server. If it names a "
            + "function, the name most likely has no schema: Mapvolt reads with the search path pg_catalog. Write the "
            + "schema of each name in that function, or give the function its own search path: ALTER FUNCTION ... SET "
            + "search_path = ...";
        var advice = error.InternalPosition > 0 ? InBody : Outside;
        var lines = ContextLines(error);
        // Without a place in a function body, the error can come from a foreign table. With more than one line, a
        // later line can come from a text value in the command that a foreign table sent to its remote server, so
        // only a single line is shown.
        if (lines.Length == 0 || (error.InternalPosition == 0 && lines.Length > 1))
        {
            return advice;
        }

        return $"{advice} PostgreSQL's context: {ForeignText.Visible(lines[^1], ContextLength)}";
    }

    /// <summary>
    /// A name in our own statement that the database does not know. Position 0 is an error inside a function, a view
    /// or a foreign server, and no inspection repairs that.
    /// </summary>
    private static bool NamesStale(Exception error) =>
        error
            is PostgresException
            {
                SqlState: PostgresErrorCodes.UndefinedTable
                    or PostgresErrorCodes.UndefinedColumn
                    or PostgresErrorCodes.UndefinedFunction
                    or PostgresErrorCodes.InvalidSchemaName,
                Position: > 0,
            };

    /// <summary>Errors of the driver and the network, as opposed to our own and to a cancelled request.</summary>
    public static bool IsDriverError(Exception error) =>
        error is NpgsqlException or TimeoutException or IOException or System.Net.Sockets.SocketException;

    /// <summary>
    /// Closes the pool. A read that runs goes on to its end, and the driver then closes its connection. It gives its
    /// place back after that, so the places are not disposed: nobody asks for their wait handle, so they hold nothing
    /// that has to be released.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _connections.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _isClosed = true;
            EndIfUnused();
        }
    }

    /// <summary>
    /// Ends when the pool is closed and every call of the driver has ended, also one that was cancelled and that nobody
    /// waits for. The connection that the driver opens to cancel a statement is closed by then. It takes no place itself,
    /// so a read that comes later is refused at once, as without it.
    /// </summary>
    public Task EndedAsync() => _ended.Task;

    /// <summary>For who took a place and does not use its connection any more.</summary>
    internal void GiveBack()
    {
        _free.Release();
        EndIfUnused();
    }

    // One side closes and then counts, the other gives its place back and then looks whether it is closed. The barrier
    // keeps the two steps in this order for other cores, so the last one sees both; without it both could miss the end.
    // A read that takes a place after that finds the pool closed and opens nothing.
    private void EndIfUnused()
    {
        Interlocked.MemoryBarrier();
        if (_isClosed && _free.CurrentCount == _places)
        {
            _ended.TrySetResult();
        }
    }

    /// <summary>
    /// The table is not the one that the configuration was checked with. The error names the layer, so that the host
    /// can inspect it again.
    /// </summary>
    public MapvoltException TableChanged(string layer, Exception? cause) =>
        new(ErrorKind.SourceUnavailable, Changed($"Source {Name}, layer {layer}"), cause) { StaleLayer = layer };

    /// <summary>
    /// The database says again that a function or operator is missing, although an inspection found the table
    /// unchanged. The layer is not stale: another inspection would not repair this.
    /// </summary>
    public MapvoltException StillMissing(string layer, Exception? cause) =>
        new(
            ErrorKind.SourceUnavailable,
            $"Source {Name}, layer {layer}: the database says that a function or operator for this layer is missing or "
                + "not visible to this server. The table has not changed. Trying again does not help until the operator "
                + "has fixed it. Ask the operator to check the log.",
            cause
        );

    private static string PostGisMissing(string where) =>
        $"{where}: the functions of PostGIS were not found in the schema of the geometry type of the table. Check that "
        + "PostGIS is installed completely and up to date there (for an extension: ALTER EXTENSION postgis UPDATE).";

    private static string Pooler(string where) =>
        $"{where}: the database did not accept the settings of this server, such as its time limit. This happens "
        + "behind a connection pooler like PgBouncer. Ask the operator to connect to PostgreSQL directly; Mapvolt "
        + "keeps its own pool.";

    /// <summary>
    /// Once per physical connection, not per request. A pooler that drops the start options without a word would take
    /// away the time limit, read only and the text of values. The driver closes the connection and gives its place back.
    /// </summary>
    private void Check(NpgsqlConnection connection)
    {
        using var command = SettingsCommand(connection);
        Refuse(command.ExecuteScalar());
    }

    private async Task CheckAsync(NpgsqlConnection connection)
    {
        await using var command = SettingsCommand(connection);
        Refuse(await command.ExecuteScalarAsync().ConfigureAwait(false));
    }

    private NpgsqlCommand SettingsCommand(NpgsqlConnection connection)
    {
        var command = new NpgsqlCommand(SettingsCheck, connection);
        command.Parameters.Add(
            new NpgsqlParameter
            {
                Value = ((long)_deadline.TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
                NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text,
            }
        );
        return command;
    }

    /// <summary>The names are for the log, through the inner exception.</summary>
    private void Refuse(object? lost)
    {
        if (lost is string names)
        {
            throw new MapvoltException(
                ErrorKind.SourceUnavailable,
                Pooler($"Source {Name}"),
                new InvalidOperationException($"These settings of the connection did not hold: {names}.")
            );
        }
    }

    private static string Changed(string where) =>
        $"{where}: the table has changed since the configuration was loaded. Ask the operator to check it.";

    private static string AdviceForSize(QueryPurpose? purpose) =>
        purpose == QueryPurpose.Features
            ? "Ask for fewer columns with PROPERTYNAME, or ask the operator to split it."
            : "Ask the operator to split it.";

    private static string Advice(QueryPurpose? purpose) =>
        purpose switch
        {
            QueryPurpose.Features =>
                "Ask for a smaller BBOX or fewer features with COUNT, or ask the operator to check the indexes of the table.",
            QueryPurpose.Count => "Ask for a smaller BBOX, or ask the operator to check the indexes of the table.",
            _ => "Zoom in, or ask the operator to check the spatial index.",
        };

    /// <summary>
    /// Three fix the text of dates, intervals and numbers, which a user or a database can change. The time zone is not
    /// ours: a view like "valid today" depends on it, so our SQL names UTC where it needs it. The search path comes last,
    /// so that it wins over one in the operator's options: every statement names the schema of each object it uses.
    /// </summary>
    private static string StartOptions(SourceDefinition definition, PostGisLimits limits) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"-c random_page_cost={definition.RandomPageCost} -c statement_timeout={(long)limits.Deadline.TotalMilliseconds} -c default_transaction_read_only=on -c jit=off -c DateStyle=ISO -c IntervalStyle=iso_8601 -c extra_float_digits=1 -c search_path=pg_catalog,pg_temp"
        );

    private static MapvoltException Wrong(SourceDefinition definition, string what)
    {
        // Only a reference may be shown. Anything else could be a connection text with a password.
        var reference = definition.Connection;
        var shown =
            reference.StartsWith("env:", StringComparison.Ordinal)
            || reference.StartsWith("file:", StringComparison.Ordinal)
                ? reference
                : "of the document";
        return new MapvoltException(
            ErrorKind.InvalidParameter,
            $"Source {definition.Name}: the connection {shown} {what}. "
                + "Write it as Host=...;Port=5432;Database=...;Username=...;Password=... "
                // Without the name of the scheme: a log hides the name of a user, and postgres is a common one.
                + "An address with :// is not supported."
        );
    }
}

/// <summary>An open connection and the right to hold it.</summary>
internal sealed class ConnectionLease(NpgsqlConnection connection, Database database) : IAsyncDisposable
{
    private bool _disposed;

    public NpgsqlConnection Connection => connection;

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            database.GiveBack();
        }
    }
}
