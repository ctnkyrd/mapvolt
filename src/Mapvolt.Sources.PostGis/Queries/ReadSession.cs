using System.Buffers;
using System.Buffers.Binary;
using System.Data;
using System.IO.Hashing;
using Mapvolt.Core;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Queries;

/// <summary>
/// One request: a single batch on a single connection, read row by row and handed out in chunks. Holds no CPU
/// slot. Columns are read in the order of the statement, so a large geometry or text never lies in managed memory.
/// </summary>
internal sealed class ReadSession(
    Database database,
    IReadOnlyList<LayerQuery> queries,
    Func<NpgsqlConnection, CancellationToken, ValueTask<MapQuery?[]>> build,
    int maxGeometryBytes,
    IMemoryLease memory,
    CancellationToken ct
) : IAsyncDisposable
{
    private const int ChunkRows = 1024;
    private const int ChunkBytes = 1024 * 1024;
    private const int FirstStaging = 64 * 1024;
    private const int CopyBuffer = 16 * 1024;

    // The built-in type numbers of PostgreSQL. A type made by a user has 16384 or more, so it never matches.
    private const uint SmallintOid = 21;
    private const uint IntegerOid = 23;
    private const uint BigintOid = 20;
    private const uint TidOid = 27;
    private const uint OidOid = 26;

    // What the driver does for this request gets this token, not ct. See DriverToken.
    private readonly DriverToken _driver = new(ct);

    private MapQuery?[]? _statements;
    private Task<RawChunk>? _step;
    private bool _givenUp; // a step was left behind, whether it has ended by now or not
    private ConnectionLease? _connection;
    private NpgsqlBatch? _batch;
    private NpgsqlDataReader? _reader;

    private int _layer;

    // The query whose statement the driver is opening right now, or -1: an error then is about that statement.
    private int _opening = -1;
    private int _sequence;
    private bool _layerOpen;
    private int _results;
    private bool _hasRow;

    // The geometry of the current row when it did not fit into the last chunk any more.
    private Stream? _geometry;
    private bool _geometryKnown;

    private byte[]? _copy;
    private readonly UInt128[] _keys = ArrayPool<UInt128>.Shared.Rent(ChunkRows);
    private readonly int[] _offsets = ArrayPool<int>.Shared.Rent(ChunkRows + 1);
    private readonly int[] _rules = ArrayPool<int>.Shared.Rent(ChunkRows);
    private INativeBlock? _staging;
    private int _stagingBytes;
    private int _rows;
    private int _bytes;

    // Only for features. The length of a text is known when its turn comes, so a row can turn out too large for the
    // chunk after it was read. It then waits in the staging, behind the rows of the chunk, and begins the next one.
    private TextStaging? _texts;
    private bool _rowWaits;

    /// <summary>Null after the last chunk of the last layer.</summary>
    public async ValueTask<RawChunk?> NextAsync()
    {
        if (_layer == queries.Count)
        {
            return null;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var step = _step = StepAsync();
            if (!await DriverToken.FinishedAsync(step, ct).ConfigureAwait(false))
            {
                // The database does not answer. The step runs on until the driver gives up, and the disposal waits for it.
                // Not for IsCompleted: the step may end before the disposal looks, and then its chunk is still ours.
                _givenUp = true;
                memory.BlocksMayStay(); // the step still holds blocks, and they come back after the lease is closed
                throw new OperationCanceledException("The request was cancelled while the database was silent.", ct);
            }

            return await step.ConfigureAwait(false);
        }
        catch (Exception error) when (ct.IsCancellationRequested && error is not MapvoltException)
        {
            throw new OperationCanceledException("The request was cancelled.", error, ct);
        }
        catch (Exception error) when (Database.IsDriverError(error))
        {
            var known = _opening >= 0;
            var query = queries[known ? _opening : Math.Min(_layer, queries.Count - 1)];
            throw database.Translate(error, query.Layer.Definition.Name, query.Purpose, layerIsKnown: known);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_givenUp)
        {
            // The driver did not give the step back in time, and the step uses the connection, the buffers and the
            // memory. All of it stays until the step ends. The connection also keeps its place in the pool of the
            // source, so the limit of connections holds while it closes.
            _ = FinishLaterAsync(_step!);
            return;
        }

        if (_connection is not null)
        {
            var close = CloseOnOwnThread();
            if (!await DriverToken.FinishedAsync(close, ct).ConfigureAwait(false))
            {
                // Only the connection stays, with its place, until it is closed. Nothing else uses it any more.
                _driver.DisposeAfter(close);
                Free();
                return;
            }
        }

        _driver.Dispose();
        Free();
    }

    /// <summary>
    /// The cancel request of the driver waits for the server, and a server that went silent never answers. That
    /// wait belongs on a thread that nobody else needs, not on the caller and not on a pool thread.
    /// </summary>
    private Task CloseOnOwnThread() =>
        Task
            .Factory.StartNew(
                () => CloseAsync().AsTask(),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            )
            .Unwrap();

    private async Task FinishLaterAsync(Task<RawChunk> step)
    {
        try
        {
            (await step.ConfigureAwait(false)).Dispose();
        }
        catch (Exception)
        {
            // Nobody waits for this chunk. The step ended with the error of a request that was given up.
        }

        try
        {
            await CloseOnOwnThread().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The connection is closed or broken, and the pool does not take a broken one back.
        }

        _driver.Dispose();
        Free();
    }

    private void Free()
    {
        _staging?.Dispose();
        _staging = null;
        _texts?.Dispose();
        _texts = null;
        if (_copy is not null)
        {
            ArrayPool<byte>.Shared.Return(_copy);
            _copy = null;
        }

        ArrayPool<UInt128>.Shared.Return(_keys);
        ArrayPool<int>.Shared.Return(_offsets);
        ArrayPool<int>.Shared.Return(_rules);
    }

    private async Task<RawChunk> StepAsync()
    {
        if (_statements is null)
        {
            await StartAsync().ConfigureAwait(false);
        }

        return await ReadChunkAsync().ConfigureAwait(false);
    }

    private async ValueTask StartAsync()
    {
        if (!queries.Any(query => query.Purpose != QueryPurpose.Map || MapQuery.HasActiveRule(query)))
        {
            _statements = new MapQuery?[queries.Count];
            return;
        }

        _connection = await database.OpenAsync(ct).ConfigureAwait(false);
        var statements = await build(_connection.Connection, _driver.Token).ConfigureAwait(false);
        if (statements.Any(s => s is not null))
        {
            // One read only transaction for the whole batch: a function of a published view may switch off the read
            // only default of the session, but not a transaction that began READ ONLY. Neither command gives a result,
            // so the results and the queries stay in step. An early end cancels, the transaction is then aborted, and
            // the driver rolls it back when the connection goes back to the pool.
            _batch = _connection.Connection.CreateBatch();
            _batch.BatchCommands.Add(new NpgsqlBatchCommand("BEGIN READ ONLY"));
            foreach (var statement in statements)
            {
                if (statement is null)
                {
                    continue;
                }

                var command = new NpgsqlBatchCommand(statement.Sql);
                foreach (var value in statement.Values)
                {
                    command.Parameters.Add(value);
                }

                _batch.BatchCommands.Add(command);
            }

            _batch.BatchCommands.Add(new NpgsqlBatchCommand("COMMIT"));

            // PostgreSQL runs the statements of the batch one after another: an error of a later statement comes at
            // NextResultAsync, after all rows of the earlier ones. So the statement being opened is the one refused.
            // These count queries, not commands of the batch, so BEGIN does not move them.
            _opening = Array.FindIndex(statements, s => s is not null);
            _reader = await _batch
                .ExecuteReaderAsync(CommandBehavior.SequentialAccess, _driver.Token)
                .ConfigureAwait(false);
            _opening = -1;
        }

        _statements = statements;
    }

    private async ValueTask<RawChunk> ReadChunkAsync()
    {
        var statement = _statements![_layer];
        if (statement is null)
        {
            return await EndLayerAsync(Empty()).ConfigureAwait(false);
        }

        var reader = _reader!;
        if (!_layerOpen)
        {
            if (_results++ > 0)
            {
                _opening = _layer;
                await reader.NextResultAsync(_driver.Token).ConfigureAwait(false);
                _opening = -1;
            }

            var misfit = Misfit(reader, statement.SortKey);
            if (misfit >= 0)
            {
                throw Retyped(reader, queries[_layer], statement.SortKey, misfit);
            }

            _hasRow = await reader.ReadAsync(_driver.Token).ConfigureAwait(false);
            _layerOpen = true;
        }

        StartChunk();
        while (_hasRow && _rows < ChunkRows)
        {
            if (_rowWaits)
            {
                _rowWaits = false;
                _offsets[++_rows] = _bytes;
                _hasRow = await reader.ReadAsync(_driver.Token).ConfigureAwait(false);
                continue;
            }

            if (!_geometryKnown)
            {
                _geometry =
                    !statement.HasGeometry || await reader.IsDBNullAsync(0, _driver.Token).ConfigureAwait(false)
                        ? null
                        : reader.GetStream(0);
                _geometryKnown = true;
            }

            var length = _geometry?.Length ?? 0;
            if (length > maxGeometryBytes)
            {
                throw new MapvoltException(
                    ErrorKind.LimitReached,
                    $"Layer {queries[_layer].Layer.Definition.Name}: one geometry has {length / 1048576.0:N1} MB, "
                        + $"the limit is {maxGeometryBytes / 1048576.0:N1} MB. Ask the operator to split it."
                );
            }

            if (_rows > 0 && length + _bytes + TextBytes > ChunkBytes)
            {
                break;
            }

            if (length > ChunkBytes)
            {
                var large = await ReadLargeAsync(reader, statement, (int)length).ConfigureAwait(false);
                return large.IsLast ? await EndLayerAsync(large).ConfigureAwait(false) : large;
            }

            await EnsureStagingAsync(_bytes + (int)length).ConfigureAwait(false);
            if (_geometry is not null)
            {
                await CopyAsync(_geometry, (int)length, _staging!, _bytes).ConfigureAwait(false);
                _bytes += (int)length;
            }

            _geometryKnown = false;
            if (statement.TextColumns > 0)
            {
                _rules[_rows] = await ReadTextsAsync(reader, statement, _rows).ConfigureAwait(false);
                _keys[_rows] = default; // the rows come in their order
                if (_rows > 0 && _bytes + (long)TextBytes > ChunkBytes)
                {
                    _rowWaits = true;
                    break;
                }
            }
            else
            {
                _rules[_rows] = (int)Number(await ReadSmallAsync(reader, 1).ConfigureAwait(false));
                _keys[_rows] = await ReadKeyAsync(reader, statement, _staging, _offsets[_rows], (int)length)
                    .ConfigureAwait(false);
            }

            _offsets[++_rows] = _bytes;
            _hasRow = await reader.ReadAsync(_driver.Token).ConfigureAwait(false);
        }

        if (_rows == 0)
        {
            return await EndLayerAsync(Empty()).ConfigureAwait(false);
        }

        if (_hasRow)
        {
            return await CloseChunkAsync(statement, isLast: false).ConfigureAwait(false);
        }

        return await EndLayerAsync(await CloseChunkAsync(statement, isLast: true).ConfigureAwait(false))
            .ConfigureAwait(false);
    }

    private int TextBytes => _texts?.Bytes ?? 0;

    private void StartChunk()
    {
        var start = _rowWaits ? _offsets[_rows] : _bytes;
        if (_rowWaits)
        {
            _staging?.Span[start.._bytes].CopyTo(_staging.Span);
            _rules[0] = _rules[_rows];
            _texts!.KeepFrom(_rows);
        }
        else
        {
            _texts?.Clear();
        }

        (_rows, _bytes, _offsets[0]) = (0, _bytes - start, 0);
    }

    /// <summary>
    /// The values of one feature. Returns what stands instead of a rule: the second column tells a surface, whose
    /// geometry the statement left out, from a row without a geometry.
    /// </summary>
    private async ValueTask<int> ReadTextsAsync(NpgsqlDataReader reader, MapQuery statement, int row)
    {
        var isSurface =
            statement.HasGeometry
            && _geometry is null
            && Number(await ReadSmallAsync(reader, 1).ConfigureAwait(false)) != 0;
        var first = statement.HasGeometry ? 2 : 0;
        var texts = _texts ??= new TextStaging(ChunkRows, ChunkBytes, RentTextsAsync);
        await texts.StartRowAsync(row, statement.TextColumns).ConfigureAwait(false);
        for (var column = 0; column < statement.TextColumns; column++)
        {
            if (await reader.IsDBNullAsync(first + column, _driver.Token).ConfigureAwait(false))
            {
                texts.EndColumn(column, isNull: true);
                continue;
            }

            var text = reader.GetStream(first + column);
            var length = (int)text.Length; // PostgreSQL has no value above 1 GB
            var at = texts.Bytes;
            await texts.AddAsync(length).ConfigureAwait(false);
            texts.EndColumn(column, isNull: false);
            await CopyAsync(text, length, texts.Block, at).ConfigureAwait(false);
        }

        return isSurface ? PostGisChunk.Surface : 0;
    }

    private ValueTask<INativeBlock> RentTextsAsync(long bytes) =>
        bytes <= int.MaxValue
            ? RentAsync((int)bytes)
            : throw new MapvoltException(
                ErrorKind.LimitReached,
                $"Layer {queries[_layer].Layer.Definition.Name}: the values of one feature have more than 2,048 MB. "
                    + "Ask for fewer columns with PROPERTYNAME."
            );

    /// <summary>One geometry above 1 MB: written straight into its own chunk, so it exists only once.</summary>
    private async ValueTask<RawChunk> ReadLargeAsync(NpgsqlDataReader reader, MapQuery statement, int length)
    {
        var hasTexts = statement.TextColumns > 0;
        var block = await RentAsync((int)PostGisChunk.Size(1, length, hasTexts)).ConfigureAwait(false);
        try
        {
            var at = PostGisChunk.DataAt(1, hasTexts);
            await CopyAsync(_geometry!, length, block, at).ConfigureAwait(false);
            _geometryKnown = false;
            var rule = hasTexts
                ? await ReadTextsAsync(reader, statement, 0).ConfigureAwait(false)
                : (int)Number(await ReadSmallAsync(reader, 1).ConfigureAwait(false));
            var key = hasTexts
                ? default
                : await ReadKeyAsync(reader, statement, block, at, length).ConfigureAwait(false);
            _hasRow = await reader.ReadAsync(_driver.Token).ConfigureAwait(false);
            // Last of all: nothing that can fail stands between this block and the chunk that returns it.
            var texts = hasTexts ? await _texts!.TakeAsync(_texts.Bytes).ConfigureAwait(false) : null;
            var chunk = new PostGisChunk(block, length, texts, statement.TextColumns)
            {
                Layer = _layer,
                Sequence = _sequence++,
                Count = 1,
                IsLast = !_hasRow,
                Encoding = statement.Encoding,
                NullIsSkipped = !hasTexts,
            };
            chunk.WriteKeys[0] = key;
            chunk.WriteOffsets[0] = 0;
            chunk.WriteOffsets[1] = length;
            chunk.WriteRules[0] = rule;
            chunk.WriteTextStarts.Clear(); // the only record starts at 0
            return chunk;
        }
        catch
        {
            block.Dispose();
            throw;
        }
    }

    /// <summary>The connection goes back as soon as the last row of the request is here, before it is decoded or drawn.</summary>
    private async ValueTask<RawChunk> EndLayerAsync(RawChunk last)
    {
        _layer++;
        _sequence = 0;
        _layerOpen = false;
        try
        {
            if (_layer == queries.Count)
            {
                await CloseAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            last.Dispose();
            throw;
        }

        return last;
    }

    private PostGisChunk Empty() =>
        new(null, 0)
        {
            Layer = _layer,
            Sequence = _sequence++,
            Count = 0,
            IsLast = true,
            Encoding = _statements![_layer]?.Encoding ?? GeometryEncoding.Twkb,
        };

    private async ValueTask<RawChunk> CloseChunkAsync(MapQuery statement, bool isLast)
    {
        var bytes = _offsets[_rows]; // without the row that waits
        var hasTexts = statement.TextColumns > 0;
        var block = await RentAsync((int)PostGisChunk.Size(_rows, bytes, hasTexts)).ConfigureAwait(false);
        INativeBlock? texts = null;
        if (hasTexts)
        {
            try
            {
                var end = _rowWaits ? _texts!.Starts[_rows] : _texts!.Bytes;
                texts = await _texts.TakeAsync(end).ConfigureAwait(false);
            }
            catch
            {
                block.Dispose();
                throw;
            }
        }

        var chunk = new PostGisChunk(block, bytes, texts, statement.TextColumns)
        {
            Layer = _layer,
            Sequence = _sequence++,
            Count = _rows,
            IsLast = isLast,
            Encoding = statement.Encoding,
            NullIsSkipped = !hasTexts,
        };
        _keys.AsSpan(0, _rows).CopyTo(chunk.WriteKeys);
        _offsets.AsSpan(0, _rows + 1).CopyTo(chunk.WriteOffsets);
        _rules.AsSpan(0, _rows).CopyTo(chunk.WriteRules);
        _staging?.Span[..bytes].CopyTo(chunk.WriteData);
        if (hasTexts)
        {
            _texts!.Starts[.._rows].CopyTo(chunk.WriteTextStarts);
        }

        return chunk;
    }

    private async ValueTask EnsureStagingAsync(int bytes)
    {
        if (bytes <= _stagingBytes)
        {
            return;
        }

        var size = Math.Min(ChunkBytes, Math.Max(bytes, Math.Max(FirstStaging, _stagingBytes * 2)));
        var larger = await RentAsync(size).ConfigureAwait(false);
        if (_staging is not null)
        {
            _staging.Span[.._bytes].CopyTo(larger.Span);
            _staging.Dispose();
        }

        (_staging, _stagingBytes) = (larger, size);
    }

    /// <summary>Grows the lease first: here, and only here, the request can wait for memory.</summary>
    private async ValueTask<INativeBlock> RentAsync(int bytes)
    {
        await memory.GrowAsync(bytes, ct).ConfigureAwait(false);
        return memory.Rent(bytes);
    }

    private async ValueTask CopyAsync(Stream source, int length, INativeBlock target, int at)
    {
        _copy ??= ArrayPool<byte>.Shared.Rent(CopyBuffer);
        while (length > 0)
        {
            var part = Math.Min(length, _copy.Length);
            await source.ReadExactlyAsync(_copy.AsMemory(0, part), _driver.Token).ConfigureAwait(false);
            _copy.AsSpan(0, part).CopyTo(target.Span[at..]);
            at += part;
            length -= part;
        }
    }

    /// <summary>Geometry hashes stand in where a key is missing, NULL or not unique, so the order never depends on the table.</summary>
    private async ValueTask<UInt128> ReadKeyAsync(
        NpgsqlDataReader reader,
        MapQuery statement,
        INativeBlock? block,
        int at,
        int length
    )
    {
        UInt128 HashOfGeometry() => block is null ? default : XxHash128.HashToUInt128(block.Span.Slice(at, length));

        if (statement.SortKey == SortKey.Geometry || await reader.IsDBNullAsync(2, _driver.Token).ConfigureAwait(false))
        {
            return HashOfGeometry();
        }

        switch (statement.SortKey)
        {
            case SortKey.Integer:
                var value = Number(await ReadSmallAsync(reader, 2).ConfigureAwait(false));
                // The sign bit turned round keeps the order of negative numbers.
                return new UInt128((ulong)value ^ (1UL << 63), statement.KeyIsUnique ? 0 : (ulong)HashOfGeometry());
            case SortKey.Text:
                var hash = await HashOfTextAsync(reader.GetStream(2)).ConfigureAwait(false);
                return statement.KeyIsUnique ? hash : new UInt128((ulong)(hash >> 64), (ulong)HashOfGeometry());
            default:
                var place = Place(await ReadSmallAsync(reader, 2).ConfigureAwait(false));
                var partition =
                    statement.SortKey == SortKey.PlaceInPartition
                        ? (uint)Number(await ReadSmallAsync(reader, 3).ConfigureAwait(false))
                        : 0;
                return new UInt128(partition, place);
        }
    }

    /// <summary>
    /// The bytes of a short column that is not NULL, valid until the next read. The getters of the driver that wait
    /// without blocking create a task for every value, which is an object per row. The stream is one object for all
    /// rows. Asking for NULL first waits for the header of the column, so that <c>GetStream</c> finds it in memory.
    /// </summary>
    private async ValueTask<ReadOnlyMemory<byte>> ReadSmallAsync(NpgsqlDataReader reader, int column)
    {
        await reader.IsDBNullAsync(column, _driver.Token).ConfigureAwait(false);
        var stream = reader.GetStream(column);
        _copy ??= ArrayPool<byte>.Shared.Rent(CopyBuffer);
        var bytes = _copy.AsMemory(0, checked((int)stream.Length));
        await stream.ReadExactlyAsync(bytes, _driver.Token).ConfigureAwait(false);
        return bytes;
    }

    /// <summary>
    /// The first column of the open statement whose type is not the one that its bytes are read as, or -1. Only the
    /// columns that this class takes apart itself are looked at: the integer key, the ctid and the tableoid. The type
    /// number comes from the description of the result, which the driver has already read, so this costs no memory.
    /// </summary>
    internal static int Misfit(NpgsqlDataReader reader, SortKey key) =>
        key switch
        {
            SortKey.Integer when !IsInteger(reader.GetDataTypeOID(2)) => 2,
            SortKey.Place or SortKey.PlaceInPartition when reader.GetDataTypeOID(2) != TidOid => 2,
            SortKey.PlaceInPartition when reader.GetDataTypeOID(3) != OidOid => 3,
            _ => -1,
        };

    private static bool IsInteger(uint type) => type is SmallintOid or IntegerOid or BigintOid;

    /// <summary>The table is not the one that the statement was built for. The cause is for the log only.</summary>
    private MapvoltException Retyped(NpgsqlDataReader reader, LayerQuery query, SortKey key, int column)
    {
        var layer = query.Layer.Definition.Name;
        var (name, expected) =
            key == SortKey.Integer ? (query.Layer.Facts.Key[0], "smallint, integer or bigint")
            : column == 2 ? ("ctid", "tid")
            : ("tableoid", "oid");
        var cause = new InvalidCastException(
            $"Layer {layer}: the database now sends column {name} as {TypeName(reader, column)}, "
                + $"but the statement was built for {expected}."
        );
        return database.TableChanged(layer, cause);
    }

    /// <summary>The driver writes -.- for a type that was made after the connection loaded the types; that one gets its number.</summary>
    private static string TypeName(NpgsqlDataReader reader, int column) =>
        reader.GetDataTypeName(column) is var name && name != "-.-" ? name : $"type {reader.GetDataTypeOID(column)}";

    /// <summary>smallint, integer, bigint or oid, as PostgreSQL sends them. An oid comes back through a cast to uint.</summary>
    private static long Number(ReadOnlyMemory<byte> bytes) =>
        bytes.Length switch
        {
            2 => BinaryPrimitives.ReadInt16BigEndian(bytes.Span),
            4 => BinaryPrimitives.ReadInt32BigEndian(bytes.Span),
            8 => BinaryPrimitives.ReadInt64BigEndian(bytes.Span),
            _ => throw new InvalidOperationException($"A number of {bytes.Length} bytes is not expected."),
        };

    /// <summary>A ctid: the block in four bytes, the place in it in two.</summary>
    private static ulong Place(ReadOnlyMemory<byte> bytes) =>
        bytes.Length == 6
            ? ((ulong)BinaryPrimitives.ReadUInt32BigEndian(bytes.Span) << 16)
                | BinaryPrimitives.ReadUInt16BigEndian(bytes.Span[4..])
            : throw new InvalidOperationException($"A ctid of {bytes.Length} bytes is not expected.");

    private async ValueTask<UInt128> HashOfTextAsync(Stream text)
    {
        _copy ??= ArrayPool<byte>.Shared.Rent(CopyBuffer);
        var read = await text.ReadAtLeastAsync(_copy, _copy.Length, throwOnEndOfStream: false, _driver.Token)
            .ConfigureAwait(false);
        if (read < _copy.Length)
        {
            return XxHash128.HashToUInt128(_copy.AsSpan(0, read));
        }

        var hash = new XxHash128();
        while (read > 0)
        {
            hash.Append(_copy.AsSpan(0, read));
            read = await text.ReadAsync(_copy, _driver.Token).ConfigureAwait(false);
        }

        return hash.GetCurrentHashAsUInt128();
    }

    /// <summary>
    /// Gives the connection back in a healthy state. If rows are still on their way, PostgreSQL gets a cancel
    /// request first: without it the driver would read the rest of the table.
    /// </summary>
    private async ValueTask CloseAsync()
    {
        var (connection, batch, reader) = (_connection, _batch, _reader);
        (_connection, _batch, _reader) = (null, null, null);
        if (connection is null)
        {
            return;
        }

        try
        {
            if (batch is not null && (_hasRow || _layer < queries.Count))
            {
                batch.Cancel();
            }

            if (reader is not null)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }

            if (batch is not null)
            {
                await batch.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception error) when (Database.IsDriverError(error) || error is OperationCanceledException)
        {
            // The rows are not wanted any more. The driver closes a connection that it cannot use again.
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
