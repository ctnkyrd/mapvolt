using System.Collections.Frozen;
using System.Data.Common;
using System.Net.Sockets;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tables;
using Npgsql;

namespace Mapvolt.Sources.PostGis;

/// <summary>
/// Lists the tables of a database, and checks each one as the server does at its start. A check runs code of whoever
/// made the view: it can fail with any error and any message, so neither ends the survey or reaches a text.
/// </summary>
public static class PostGisSurvey
{
    /// <summary>A name in SQL, always in double quotes.</summary>
    public static string Quote(string name) => SqlName.Quote(name);

    /// <summary>
    /// <paramref name="progress"/> gets the tables that are done and all listed ones: once 0 after the listing, then
    /// after each table, one call at a time. The checks start in the order of the listing. Every connection is given
    /// back, also when <paramref name="ct"/> stops the survey.
    /// </summary>
    /// <exception cref="SurveyException">There is no survey, and why.</exception>
    public static Task<Survey> RunAsync(
        SourceDefinition source,
        Func<string, string?> resolve,
        IProjection projection,
        SurveyOptions options,
        Action<int, int>? progress,
        CancellationToken ct
    ) => RunAsync(source, resolve, projection, options, progress, refusePowerful: true, ct);

    /// <param name="refusePowerful">False only in tests, whose user is a superuser.</param>
    internal static async Task<Survey> RunAsync(
        SourceDefinition source,
        Func<string, string?> resolve,
        IProjection projection,
        SurveyOptions options,
        Action<int, int>? progress,
        bool refusePowerful,
        CancellationToken ct
    )
    {
        var text = resolve(source.Connection);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new SurveyException(SurveyStop.NoValue);
        }

        PostGisSource reader;
        try
        {
            var limits = new PostGisLimits { MaxConnections = options.Parallel };
            reader = new PostGisSource(source, _ => text, projection, limits);
        }
        catch (MapvoltException)
        {
            throw new SurveyException(SurveyStop.NotAConnection);
        }
        catch (NotSupportedException error)
        {
            throw new SurveyException(SurveyStop.ConnectionFailed, inner: error);
        }

        await using (reader.ConfigureAwait(false))
        {
            return await new SurveyRun(reader, options, progress).RunAsync(refusePowerful, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>One survey, on the one pool of its source.</summary>
internal sealed class SurveyRun(PostGisSource source, SurveyOptions options, Action<int, int>? progress)
{
    private const int MostColumns = 20_000; // the listing asks for one more
    private const string LayerName = "table";

    /// <summary>The classes of SQLSTATE that can mean a lost connection. A view can raise each of them as well.</summary>
    private static readonly string[] _connectionStates = ["08", "28", "3D", "53", "57P", "XX"];

    private readonly Lock _gate = new();
    private int _done;
    private int _total;

    public async Task<Survey> RunAsync(bool refusePowerful, CancellationToken ct)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(options.TotalTime);
        var (counts, tables) = await ListAsync(refusePowerful, time.Token, ct).ConfigureAwait(false);
        _total = tables.Length;
        progress?.Invoke(0, _total);
        var found = new SurveyedTable[_total];
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = options.Parallel, CancellationToken = ct };
        // The first error cancels the other checks, and is thrown when they have ended.
        await Parallel.ForAsync(0, _total, parallel, CheckOneAsync).ConfigureAwait(false);
        return new Survey([.. found], (int)Math.Max(0, counts.Tables - _total), counts.WideRights)
        {
            Partitions = (int)counts.Partitions,
        };

        async ValueTask CheckOneAsync(int i, CancellationToken stop)
        {
            found[i] = await CheckAsync(tables[i], stop, time.Token).ConfigureAwait(false);
            lock (_gate)
            {
                _done++;
                progress?.Invoke(_done, _total);
            }
        }
    }

    /// <summary>
    /// No code of a view runs here, so an error is what it says. Nobody waits for a silent database after the end of
    /// <paramref name="time"/>: the statement and its connection then end at the limits of the source.
    /// </summary>
    private async Task<(DraftCounts, DraftColumn[][])> ListAsync(
        bool refusePowerful,
        CancellationToken time,
        CancellationToken ct
    )
    {
        var isOpen = false;
        try
        {
            return await ReadAsync().WaitAsync(time).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SurveyException(SurveyStop.ListingTooSlow);
        }
        catch (Exception error) when (error is not (SurveyException or OperationCanceledException))
        {
            // Also errors of .NET itself, for example a certificate file that holds none.
            throw new SurveyException(ReasonOf(error, isOpen), inner: error);
        }

        async Task<(DraftCounts, DraftColumn[][])> ReadAsync()
        {
            await using var lease = await source.Database.OpenAsync(CancellationToken.None).ConfigureAwait(false);
            isOpen = true;
            var catalog = new Catalog(lease.Connection, CancellationToken.None);
            var counts = await catalog.DraftCountsAsync(options.Schema).ConfigureAwait(false);
            Require(!counts.IsPowerful || !refusePowerful, SurveyStop.PowerfulUser);
            Require(counts.HasSchema, SurveyStop.NoSchema);
            Require(counts.HasPostGis, SurveyStop.NoPostGis);
            var columns = await catalog.DraftColumnsAsync(options.Schema).ConfigureAwait(false);
            var tables = columns.GroupBy(c => (c.Schema, c.Table)).Select(g => g.ToArray()).ToArray();
            Require(tables.Length <= options.MostTables, SurveyStop.TooManyTables);
            Require(columns.Count <= MostColumns, SurveyStop.TooManyColumns);
            return (counts, tables);
        }

        static void Require(bool holds, SurveyStop otherwise) => _ = holds ? 0 : throw new SurveyException(otherwise);
    }

    private static SurveyStop ReasonOf(Exception error, bool isOpen)
    {
        // An error of TLS, for example, has none of these three causes: somebody did answer.
        var isSilent = false;
        for (var cause = error; cause is not null; cause = cause.InnerException)
        {
            isSilent |= cause is SocketException or IOException or TimeoutException;
        }

        return (error as PostgresException)?.SqlState switch
        {
            null when error is MapvoltException => SurveyStop.Pooler, // the check of the settings
            null => isSilent ? SurveyStop.NoAnswer : SurveyStop.ConnectionFailed,
            PostgresErrorCodes.TooManyConnections => SurveyStop.TooManyConnections,
            PostgresErrorCodes.InvalidCatalogName => SurveyStop.NoDatabase,
            PostgresErrorCodes.ProtocolViolation => SurveyStop.Pooler,
            PostgresErrorCodes.QueryCanceled when isOpen => SurveyStop.ListingTooSlow,
            ['2', '8', ..] => SurveyStop.LoginRefused,
            ['5', '7', 'P', ..] => SurveyStop.ConnectionFailed,
            _ => isOpen ? SurveyStop.ListingFailed : SurveyStop.ConnectionFailed,
        };
    }

    /// <summary>
    /// The rights count before every other reason: advice for a closed table would open it. The first column that is
    /// accepted wins, else the problem of the first one counts. All of it shares one time and one second try.
    /// </summary>
    private async Task<SurveyedTable> CheckAsync(DraftColumn[] all, CancellationToken stop, CancellationToken total)
    {
        var readable = all.Where(c => c.IsReadable).ToArray();
        var shapes = (readable.Length > 0 ? readable : all).Where(c => !c.IsGeography).ToArray();
        var drawn = shapes.Where(c => !c.IsSurface).ToArray();
        var first = drawn.Concat(shapes).Concat(readable).Concat(all).First();
        TableProblem? problem =
            readable.Length == 0 ? new(TableProblemKind.NoRight, "The user of the connection may not read it.")
            : !IsHeld(first) ? new(TableProblemKind.Name, "A document cannot hold the name.")
            : shapes.Length == 0 ? new(TableProblemKind.Geography, "The type geography is not supported.")
            : drawn.Length == 0 ? new(TableProblemKind.Surface, "TIN, triangle and polyhedral surface are not drawn.")
            : null;
        if (problem is not null)
        {
            return Result(readable, first, null, problem);
        }

        using var time = CancellationTokenSource.CreateLinkedTokenSource(stop, total);
        time.CancelAfter(options.TableTime);
        var mayRepeat = true;
        foreach (var column in drawn)
        {
            var (facts, found, isLost) = await InspectAsync(column, stop, time.Token).ConfigureAwait(false);
            if (isLost && mayRepeat && await ProbeAsync(stop, time.Token).ConfigureAwait(false))
            {
                mayRepeat = false;
                (facts, found, isLost) = await InspectAsync(column, stop, time.Token).ConfigureAwait(false);
            }

            if (facts is not null || isLost)
            {
                return Result(readable, column, facts, isLost && time.IsCancellationRequested ? _timedOut : found);
            }

            problem ??= found;
        }

        return Result(readable, first, null, problem);
    }

    /// <summary>The document reads a name with a dot or with quotes at its start as SQL does, so as another table.</summary>
    private static bool IsHeld(DraftColumn column) =>
        SqlName.TryParseTable($"{column.Schema}.{column.Table}", out var schema, out var table)
        && (schema, table) == (column.Schema, column.Table);

    /// <summary>Lost: it looks like an error of the connection, which only a new connection can tell.</summary>
    private async Task<(LayerFacts? Facts, TableProblem? Problem, bool IsLost)> InspectAsync(
        DraftColumn column,
        CancellationToken stop,
        CancellationToken time
    )
    {
        stop.ThrowIfCancellationRequested();
        if (time.IsCancellationRequested)
        {
            return (null, _timedOut, false);
        }

        var layer = Layer(column);
        try
        {
            return (await source.InspectAsync(layer, time).ConfigureAwait(false), null, false);
        }
        catch (Exception error)
        {
            stop.ThrowIfCancellationRequested();
            var isLost = IsOfConnection(error);
            var isLate = time.IsCancellationRequested && (isLost || error is not MapvoltException);
            return isLate ? (null, _timedOut, false) : (null, ProblemOf(error), isLost);
        }
        finally
        {
            source.Forget(layer);
        }
    }

    /// <summary>False: no place was free or the time is over, and neither says that the connection is lost.</summary>
    private async Task<bool> ProbeAsync(CancellationToken stop, CancellationToken time)
    {
        try
        {
            await source.Database.ProbeAsync(time).WaitAsync(time).ConfigureAwait(false);
            return true;
        }
        catch (Exception error)
        {
            stop.ThrowIfCancellationRequested();
            if (time.IsCancellationRequested || error is MapvoltException { Kind: ErrorKind.Busy })
            {
                return false;
            }

            var isFull = error is PostgresException { SqlState: PostgresErrorCodes.TooManyConnections };
            var reason = isFull ? SurveyStop.TooManyConnections : SurveyStop.ConnectionLost;
            throw new SurveyException(reason, Volatile.Read(ref _done), _total, error);
        }
    }

    private static bool IsOfConnection(Exception error) =>
        error is MapvoltException { Kind: ErrorKind.SourceUnavailable or ErrorKind.Busy, InnerException: { } cause }
        && (
            cause is PostgresException { SqlState: var state }
                ? _connectionStates.Any(s => state.StartsWith(s, StringComparison.Ordinal))
                : cause is not FunctionFailedException
        );

    /// <summary>The text of our own refusals, and for an error of the database only its SQLSTATE.</summary>
    private static TableProblem ProblemOf(Exception error)
    {
        const string Prefix = $"Layer {LayerName}: ";
        const string Refused =
            "The database refused a right (error 42501) when the server read it, although the user of the connection "
            + "may read its geometry column. What is missing lies behind it: a right on a table or function that it "
            + "uses, or USAGE on the schema that holds PostGIS. The PostgreSQL log names it. Check who may see that "
            + "data before you give a right.";
        const string NoKey =
            "It has no key, and the user of the connection may read single columns only, so a map cannot tell its rows "
            + "apart. Add it under layers with source, table, geometry and key: <column>, a column that is unique and "
            + "never NULL. If the user may not read that column, grant SELECT on that one column only, never on the "
            + "whole table.";
        var known = error as MapvoltException;
        var text = known?.Message ?? "";
        text = text.StartsWith(Prefix, StringComparison.Ordinal) ? text[Prefix.Length..] : text;
        return (known?.Kind, known?.InnerException) switch
        {
            // No connection was free, or the statement ran out of time. Any other Busy is an error of the table.
            (ErrorKind.Busy, null or PostgresException { SqlState: PostgresErrorCodes.QueryCanceled }) => _timedOut,
            (_, SridException { Srid: 0 }) => new(TableProblemKind.NoSrid, text),
            (_, SridException other) => new(TableProblemKind.OtherSrid, text, other.Srid),
            (_, NoKeyException) => new(TableProblemKind.Other, NoKey),
            // Any view can raise this code, so it never leads to advice to grant. NoRight comes from the listing alone.
            (ErrorKind.InvalidParameter, PostgresException { SqlState: PostgresErrorCodes.InsufficientPrivilege }) =>
                new(TableProblemKind.Other, Refused),
            // Not our text for the server: it has a statement to run, and a view can lead an administrator there.
            (ErrorKind.InvalidParameter, PostgresException { SqlState: var state }) => new(
                TableProblemKind.Other,
                $"A function or foreign table behind it failed (error {state}): a name was not found. Mapvolt reads "
                    + "with the search path pg_catalog, so a name in a function needs its schema. If it has one, the "
                    + "object is missing. The PostgreSQL log names it."
            ),
            (ErrorKind.InvalidParameter or ErrorKind.UnsupportedOperation, _) => new(TableProblemKind.Other, text),
            (_, DbException { SqlState: { } state }) => Other($"The database reported error {state}"),
            (null, _) => Other("The answer of the database was not understood"),
            _ => Other("The connection to the database failed"),
        };

        static TableProblem Other(string what) => new(TableProblemKind.Other, $"{what} when the server read it.");
    }

    private static readonly TableProblem _timedOut = new(TableProblemKind.TimedOut, "It was not checked in time.");

    /// <summary>It names the column and nothing else, as a new document does.</summary>
    private LayerDefinition Layer(DraftColumn column) =>
        new(
            LayerName,
            LayerName,
            "",
            source.Database.Name,
            $"{column.Schema}.{column.Table}",
            column.Name,
            Srid: null,
            Key: [],
            Filter: null,
            Extent: null,
            LayerServices.Wms | LayerServices.Wfs,
            Properties: null,
            Refresh: null,
            OverviewMode.Auto,
            FinestLevel: null,
            FrozenDictionary<string, LayerRights>.Empty
        );

    /// <summary>Without the columns and warnings of the inspection: a table can have 1,600 of each.</summary>
    private static SurveyedTable Result(
        DraftColumn[] readable,
        DraftColumn at,
        LayerFacts? facts,
        TableProblem? problem
    )
    {
        var others = readable.Where(c => !c.IsGeography && c != at).Select(c => c.Name);
        var candidates = (facts?.Columns ?? [])
            .Where(c => c.Type is AttributeType.Int32 or AttributeType.Int64 or AttributeType.Text)
            .Select(c => c.Name);
        return new(
            at.Schema,
            at.Table,
            $"{SqlName.Quote(at.Schema)}.{SqlName.Quote(at.Table)}",
            at.Name,
            [.. others],
            facts is not null && GeometryTypmod.Srid(at.Typmod) == 0 ? int.Parse(facts.Crs.Id.AsSpan(5)) : null,
            facts is null ? null : facts with { Columns = [], Warnings = [] },
            problem,
            at.RightsOnColumns,
            at.RowSecurity,
            at.PostGisSchema,
            [.. candidates.Take(6)]
        )
        {
            // Said here, because the warnings of the facts are dropped.
            SridNotChecked =
                facts?.Warnings.Any(w => InspectionWarnings.KindOf(w) == InspectionWarning.SridNotChecked) == true,
        };
    }
}
