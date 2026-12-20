using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Decoding;
using Mapvolt.Sources.PostGis.Queries;
using Mapvolt.Sources.PostGis.Tables;
using Npgsql;

namespace Mapvolt.Sources.PostGis;

/// <summary>Reads one PostGIS database.</summary>
internal sealed class PostGisSource : IVectorSource, IAsyncDisposable
{
    private readonly SourceDefinition _definition;
    private readonly PostGisLimits _limits;
    private readonly Inspector _inspector;
    private readonly Database _database;

    // What InspectAsync found and the contracts do not carry: kind of table, declared type, types of the columns.
    private readonly ConcurrentDictionary<(string Table, string? Geometry), TableInfo> _tables = new();

    public PostGisSource(
        SourceDefinition definition,
        Func<string, string?> resolve,
        IProjection projection,
        PostGisLimits limits
    )
    {
        _definition = definition;
        _limits = limits;
        _inspector = new Inspector(projection, limits);
        _database = new Database(definition, resolve, limits);
    }

    /// <summary>
    /// <c>SourceUnavailable</c> and <c>Busy</c> may pass by themselves. Every other error says that the document
    /// and the database do not fit together, and a second attempt will not help.
    /// </summary>
    public async ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct)
    {
        // The work runs on its own task, so that a database that does not answer cannot hold the caller past ct.
        // The connection and its place in the pool stay with the work until the driver gives it up.
        var driver = new DriverToken(ct);
        var work = InspectOnConnectionAsync(layer, ct, driver.Token);
        driver.DisposeAfter(work);
        try
        {
            if (!await DriverToken.FinishedAsync(work, ct).ConfigureAwait(false))
            {
                throw new OperationCanceledException("The inspection was cancelled while the database was silent.", ct);
            }

            return await work.ConfigureAwait(false);
        }
        catch (Exception error) when (ct.IsCancellationRequested && error is not MapvoltException)
        {
            throw new OperationCanceledException("The inspection was cancelled.", error, ct);
        }
        catch (Exception error) when (Database.IsDriverError(error))
        {
            throw _database.Translate(error, layer.Name);
        }
    }

    private async Task<LayerFacts> InspectOnConnectionAsync(
        LayerDefinition layer,
        CancellationToken ct,
        CancellationToken driver
    )
    {
        TableInfo? table = null;
        try
        {
            await using var lease = await _database.OpenAsync(ct).ConfigureAwait(false);
            var catalog = new Catalog(lease.Connection, driver);
            table = await catalog.FindTableAsync(layer).ConfigureAwait(false);
            var facts = await _inspector.InspectAsync(catalog, layer, table).ConfigureAwait(false);
            _tables[(layer.Table, layer.Geometry)] = table;
            return facts;
        }
        catch (PostgresException error)
            when (table is not null && error.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            // Only once the table is known. Before that, the same code is about the connection or the catalogs.
            throw Catalog.RefuseUnreadable(layer, table, error);
        }
    }

    public async IAsyncEnumerable<RawChunk> ReadAsync(
        IReadOnlyList<LayerQuery> queries,
        IMemoryLease memory,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        await using var session = new ReadSession(
            _database,
            queries,
            (connection, token) => BuildAsync(queries, connection, token),
            _limits.MaxGeometryBytes,
            memory,
            ct
        );
        while (await session.NextAsync().ConfigureAwait(false) is { } chunk)
        {
            yield return chunk;
        }
    }

    public DecodeResult Decode(RawChunk chunk, IMemoryLease memory) =>
        GeometryDecoder.Decode(
            chunk,
            nullIsSkipped: chunk is PostGisChunk { NullIsSkipped: true },
            _database.Name,
            memory
        );

    /// <summary>
    /// Not built yet. Null would be a wrong answer: it says that the table has no counters, and whoever asks would
    /// never see a change.
    /// </summary>
    public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) =>
        throw new NotSupportedException(
            "The PostGIS source does not watch tables for changes yet. That comes with work package 9, the overviews."
        );

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    private async ValueTask<MapQuery?[]> BuildAsync(
        IReadOnlyList<LayerQuery> queries,
        NpgsqlConnection connection,
        CancellationToken ct
    )
    {
        var statements = new MapQuery?[queries.Count];
        for (var i = 0; i < statements.Length; i++)
        {
            var layer = queries[i].Layer.Definition;
            if (!_tables.TryGetValue((layer.Table, layer.Geometry), out var table))
            {
                // A layer that another instance inspected. On the same connection: a request never holds two.
                try
                {
                    table = await new Catalog(connection, ct).FindTableAsync(layer).ConfigureAwait(false);
                }
                catch (MapvoltException error) when (error.Kind == ErrorKind.InvalidParameter)
                {
                    // The text would name the schema, and a dropped table would look like a mistake of the request.
                    throw _database.TableChanged(layer.Name, error);
                }

                _tables[(layer.Table, layer.Geometry)] = table;
            }

            // The cache may hold a table that was made again since the facts of the query were taken.
            if (!table.Fits(queries[i].Layer.Facts))
            {
                throw _database.TableChanged(layer.Name, cause: null);
            }

            try
            {
                statements[i] = MapQuery.Build(queries[i], table, _definition.Transfer);
            }
            catch (MapvoltException error) when (error.Kind == ErrorKind.SourceUnavailable)
            {
                // A condition that the facts cannot show to be wrong would be inspected again for ever. It stays a
                // doubt, and the log carries the reason.
                throw _database.TableChanged(layer.Name, error, stale: !table.ColumnsFit(queries[i].Layer.Facts));
            }
        }

        return statements;
    }
}
