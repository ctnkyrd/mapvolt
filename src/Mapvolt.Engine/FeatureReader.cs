using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>Numbers of the design that are not in the document. Tests make them smaller.</summary>
internal sealed record FeatureRules
{
    /// <summary>The normal class waits this long for its first slot, or for memory at the door.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>A page that asks for more features than this is in the heavy class.</summary>
    public int HeavyCount { get; init; } = 10_000;

    /// <summary>Booked before the query begins.</summary>
    public long FirstBytes { get; init; } = MemoryBudget.WorkBytes;
}

/// <summary>Reads pages of features. One instance for each configuration. Owns neither the budget nor the slots.</summary>
public sealed class FeatureReader
{
    private const long CountBytes = 1L << 20;

    // A call to the projection cannot be stopped, and a chunk can hold millions of vertices.
    private const int SliceVertices = 16_384;

    private readonly IVectorSources _sources;
    private readonly IProjection _projection;
    private readonly MemoryBudget _budget;
    private readonly CpuSlots _slots;
    private readonly FeatureRules _rules;

    public FeatureReader(IVectorSources sources, IProjection projection, MemoryBudget budget, CpuSlots slots)
        : this(sources, projection, budget, slots, new FeatureRules()) { }

    internal FeatureReader(
        IVectorSources sources,
        IProjection projection,
        MemoryBudget budget,
        CpuSlots slots,
        FeatureRules rules
    )
    {
        _sources = sources;
        _projection = projection;
        _budget = budget;
        _slots = slots;
        _rules = rules;
    }

    /// <summary>
    /// The finished page, or an error and nothing else. Every row of the page is written, or there is no page.
    /// </summary>
    /// <exception cref="UnwritableFeatureException">The first row of the page that cannot be written.</exception>
    public ValueTask<FeaturePage> ReadAsync(
        FeatureRequest request,
        IFeatureWriter writer,
        LimitSettings limits,
        CancellationToken ct
    )
    {
        // One row more is asked for, so the largest number has no page.
        ArgumentOutOfRangeException.ThrowIfNegative(request.Count);
        ArgumentOutOfRangeException.ThrowIfEqual(request.Count, int.MaxValue);
        ArgumentOutOfRangeException.ThrowIfNegative(request.StartIndex);
        return WithinAsync(
            limits.Deadline,
            Texts.PageDeadline,
            (clock, both) => ReadPageAsync(request, writer, clock, both),
            ct
        );
    }

    /// <summary>The number of features. Exact or an error, never an estimate.</summary>
    public ValueTask<long> CountAsync(
        CompiledLayer layer,
        Box? box,
        RowFilter? filter,
        LimitSettings limits,
        CancellationToken ct
    ) => WithinAsync(limits.Deadline, Texts.CountDeadline, (_, both) => ReadNumberAsync(layer, box, filter, both), ct);

    /// <summary>A box of a request in table units. Null: nothing is left of it.</summary>
    public ValueTask<Box?> ToTableAsync(
        Crs from,
        Box box,
        CompiledLayer layer,
        LimitSettings limits,
        CancellationToken ct
    ) =>
        WithinAsync(
            limits.Deadline,
            Texts.PageDeadline,
            (clock, both) => TransformAsync(from, box, layer, clock, both),
            ct
        );

    /// <summary>
    /// The client comes first: if it has left, nobody wants to know what failed meanwhile. After the deadline every
    /// error but those written for the client gets the text of the deadline, as for maps. A cancellation that nobody
    /// asked for is an error of the part that made it. All other errors stay as they are. A refusal with a cause is
    /// counted, also one by the deadline at the door.
    /// </summary>
    private async ValueTask<T> WithinAsync<T>(
        TimeSpan limit,
        Func<TimeSpan, MapvoltException> late,
        Func<StageClock, CancellationToken, Task<T>> work,
        CancellationToken ct
    )
    {
        using var deadline = new CancellationTokenSource(limit);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            return await work(new StageClock(limit), both.Token).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception e)
            when (deadline.IsCancellationRequested && e is not (MapvoltException or UnwritableFeatureException))
        {
            var error = late(limit);
            if (e is OperationCanceledException)
            {
                error.Data["cause"] = e.Data["cause"];
                Count(error);
                throw error;
            }
            throw new MapvoltException(error.Kind, error.Message, e); // for the log
        }
        catch (OperationCanceledException e)
        {
            throw new InvalidOperationException("A part of the request was cancelled, but nobody asked for it.", e);
        }
        catch (MapvoltException e)
        {
            Count(e);
            throw;
        }
    }

    private void Count(MapvoltException error) =>
        _budget.Load.CountPage(error, _budget.BytesHeld(MemoryShare.Features));

    /// <summary>
    /// One loop, and no second task that reads ahead. A slot is held only inside the loop body and for the head, never
    /// while the source waits. The query is closed before the last slot is asked for. The permit goes back here; the
    /// bytes and their memory go to the page, or back here after any error.
    /// </summary>
    private async Task<FeaturePage> ReadPageAsync(
        FeatureRequest request,
        IFeatureWriter writer,
        StageClock clock,
        CancellationToken ct
    )
    {
        var isHeavy = request.Count > _rules.HeavyCount;
        using var permit = isHeavy ? await EnterHeavyAsync(ct).ConfigureAwait(false) : null;
        var memory = await OpenAsync(_rules.FirstBytes, PatienceOf(isHeavy, clock), ct).ConfigureAwait(false);
        var bytes = new NativeWriter(memory, ct, _budget.LargestPage);
        var begins = true;
        try
        {
            var rows = await WriteRowsAsync().ConfigureAwait(false);
            var (returned, more) = (Math.Min(rows, request.Count), rows > request.Count);
            using (await RentSlotAsync().ConfigureAwait(false))
            {
                writer.WriteEnd(more, bytes);
                bytes.BeginHead();
                writer.WriteHead(returned, more, bytes);
            }
            bytes.Finish();
            memory.Shrink();
            return new FeaturePage(bytes, memory, writer.ContentType, returned, more);
        }
        catch
        {
            bytes.Dispose();
            memory.Dispose();
            throw;
        }

        // The number of rows that came: one more than the page may have, if there are more.
        async Task<int> WriteRowsAsync()
        {
            var most = request.Count + 1;
            var source = _sources.Get(request.Layer.Definition.Source);
            var query = new LayerQuery(
                request.Layer,
                QueryPurpose.Features,
                request.Box,
                request.Filter,
                Style: null,
                ScaleDenominator: 0,
                Tolerance: 0,
                new PageRange(most, request.StartIndex, AfterKey: null),
                [.. request.Layer.Facts.Key, .. request.Columns]
            );
            var (rows, sequence, isComplete) = (0, 0, false);
            await ForEachAsync(
                    source.ReadAsync([query], memory, ct),
                    async chunk =>
                    {
                        if (isComplete || chunk.Layer != 0 || chunk.Sequence != sequence++ || chunk.Count > most - rows)
                        {
                            throw new InvalidOperationException("The source returned a chunk that nobody asked for.");
                        }
                        isComplete = chunk.IsLast;
                        var count = Math.Min(chunk.Count, request.Count - rows);
                        rows += chunk.Count;
                        if (count > 0)
                        {
                            using var slot = await RentSlotAsync().ConfigureAwait(false);
                            Write(source, chunk, count, slot);
                        }
                    },
                    ct
                )
                .ConfigureAwait(false);
            return isComplete
                ? rows
                : throw new InvalidOperationException("The source ended before the last chunk of the page.");
        }

        // Only the first one can be refused. Later the work is paid already.
        ValueTask<CpuSlots.SlotRental> RentSlotAsync()
        {
            var isFirst = begins;
            begins = false;
            return isFirst
                ? RentFirstSlotAsync(isHeavy, clock, ct)
                : _slots.RentAsync(Timeout.InfiniteTimeSpan, begins: false, ct);
        }

        void Write(IVectorSource source, RawChunk chunk, int count, CpuSlots.SlotRental slot)
        {
            var decoded = source.Decode(chunk, memory);
            using var shapes = decoded.Batch;
            if (decoded.FirstSkipped >= 0 && decoded.FirstSkipped < count)
            {
                throw Unwritable(request.Layer, chunk, decoded.FirstSkipped, hasNoPlace: false);
            }
            if (!HasEveryRow(shapes.SourceRow, count))
            {
                throw new InvalidOperationException("The decoder lost a row and did not say which.");
            }
            if (request.Layer.Facts.Crs.Id == request.Crs.Id)
            {
                writer.WriteBatch(chunk, count, shapes, shapes.Xy, bytes);
                return;
            }
            var stored = MemoryMarshal.AsBytes(shapes.Xy);
            using var copy = memory.Rent(stored.Length);
            stored.CopyTo(copy.Span);
            var xy = MemoryMarshal.Cast<byte, double>(copy.Span);
            var failed = TransformInSlices(slot, request.Layer.Facts.Crs, request.Crs, xy, ct);
            if (failed >= 0 && RowOf(shapes, failed) is var row && row < count)
            {
                throw Unwritable(request.Layer, chunk, row, hasNoPlace: true);
            }
            writer.WriteBatch(chunk, count, shapes, xy, bytes);
        }
    }

    /// <summary>
    /// The first vertex that failed, or -1. The token is looked at before each slice, so that the deadline can end the
    /// work on a large chunk. Nothing is transformed after a slice with such a vertex: what comes later belongs to no row
    /// before it, so no page is written with it.
    /// </summary>
    private int TransformInSlices(ICpuSlot slot, Crs from, Crs to, Span<double> xy, CancellationToken ct)
    {
        const int Numbers = 2 * SliceVertices;
        for (var start = 0; start < xy.Length; start += Numbers)
        {
            ct.ThrowIfCancellationRequested();
            var failed = _projection.Transform(slot, from, to, xy.Slice(start, Math.Min(Numbers, xy.Length - start)));
            if (failed >= 0)
            {
                return (start / 2) + failed;
            }
        }

        return -1;
    }

    /// <summary>
    /// What the writer relies on: every row before <paramref name="count"/> has a shape, perhaps <c>Empty</c> for
    /// NULL, and shapes come in the order of their rows. Later rows may be missing: they are not written.
    /// </summary>
    private static bool HasEveryRow(ReadOnlySpan<int> rows, int count)
    {
        var (last, next) = (0, 0); // next: the first row that has no shape yet
        foreach (var row in rows)
        {
            if (row < last || (row > next && row < count))
            {
                return false;
            }
            next += row == next ? 1 : 0;
            last = row;
        }
        return next >= count;
    }

    private static int RowOf(GeometryBatch shapes, int vertex)
    {
        var shape = 0;
        while (shapes.FirstVertex[shapes.FirstRing[shapes.FirstPart[shape + 1]]] <= vertex)
        {
            shape++;
        }
        return shapes.SourceRow[shape];
    }

    private static UnwritableFeatureException Unwritable(CompiledLayer layer, RawChunk rows, int row, bool hasNoPlace)
    {
        var key = layer.Facts.Key.Select(
            (_, column) => rows.TryValue(row, column, out var text) ? Encoding.UTF8.GetString(text) : null
        );
        return new UnwritableFeatureException([.. key], hasNoPlace);
    }

    /// <summary>Needs no slot: it reads one number.</summary>
    private async Task<long> ReadNumberAsync(CompiledLayer layer, Box? box, RowFilter? filter, CancellationToken ct)
    {
        using var permit = await EnterHeavyAsync(ct).ConfigureAwait(false);
        using var memory = await OpenAsync(CountBytes, Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        var source = _sources.Get(layer.Definition.Source);
        var query = new LayerQuery(layer, QueryPurpose.Count, box, filter, Style: null, 0, 0, Page: null);
        long? number = null;
        await ForEachAsync(
                source.ReadAsync([query], memory, ct),
                chunk =>
                {
                    if (
                        number is not null
                        || chunk is not { Layer: 0, Sequence: 0, Count: 1, IsLast: true }
                        || !chunk.TryValue(0, 0, out var text)
                        || !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                    )
                    {
                        throw new InvalidOperationException("The source returned something else than one number.");
                    }
                    number = value;
                    return Task.CompletedTask;
                },
                ct
            )
            .ConfigureAwait(false);
        return number ?? throw new InvalidOperationException("The source returned no number.");
    }

    /// <summary>
    /// Each chunk is disposed after its work. If the work or the source fails, an error while the query closes does not
    /// replace that error.
    /// </summary>
    private static async Task ForEachAsync(
        IAsyncEnumerable<RawChunk> source,
        Func<RawChunk, Task> work,
        CancellationToken ct
    )
    {
        var chunks = source.GetAsyncEnumerator(ct);
        try
        {
            while (await chunks.MoveNextAsync().ConfigureAwait(false))
            {
                using var chunk = chunks.Current;
                await work(chunk).ConfigureAwait(false);
            }
        }
        catch
        {
            try
            {
                await chunks.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The first error is the reason. The query is closed or broken either way.
            }
            throw;
        }
        await chunks.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<Box?> TransformAsync(
        Crs from,
        Box box,
        CompiledLayer layer,
        StageClock clock,
        CancellationToken ct
    )
    {
        var table = layer.Facts.Crs;
        if (from.Id == table.Id)
        {
            return box;
        }
        var area = from.AreaOfUse;
        var cut = new Box(
            Math.Max(box.MinX, area.MinX),
            Math.Max(box.MinY, area.MinY),
            Math.Min(box.MaxX, area.MaxX),
            Math.Min(box.MaxY, area.MaxY)
        );
        if (!(cut.MinX <= cut.MaxX && cut.MinY <= cut.MaxY)) // a point is a box too, NaN is not
        {
            return null;
        }
        using var slot = await RentFirstSlotAsync(isHeavy: false, clock, ct).ConfigureAwait(false);
        return _projection.TransformBounds(slot, from, table, cut);
    }

    // ---- the door

    /// <summary>
    /// Infinite for the heavy class, and if the deadline comes before the end of the patience. The token ends the wait
    /// then, and the client reads the text of the deadline.
    /// </summary>
    private TimeSpan PatienceOf(bool isHeavy, StageClock clock) =>
        isHeavy || clock.Left <= _rules.Patience ? Timeout.InfiniteTimeSpan : _rules.Patience;

    private ValueTask<CpuSlots.SlotRental> RentFirstSlotAsync(bool isHeavy, StageClock clock, CancellationToken ct)
    {
        var patience = PatienceOf(isHeavy, clock);
        TimeSpan? left = patience == Timeout.InfiniteTimeSpan ? clock.Left : null;
        return _slots.RentAsync(patience, begins: true, ct, left);
    }

    private Task<CpuSlots.HeavyPermit> EnterHeavyAsync(CancellationToken ct) =>
        AtDoorAsync("heavy permit", _slots.EnterHeavyAsync(Timeout.InfiniteTimeSpan, ct));

    private async Task<MemoryLease> OpenAsync(long first, TimeSpan patience, CancellationToken ct)
    {
        const string Cause = "memory at the start";
        return await AtDoorAsync(Cause, _budget.OpenFeaturesAsync(first, patience, ct)).ConfigureAwait(false)
            ?? throw Texts.Busy(Cause);
    }

    /// <summary>Notes what the request was waiting for when the deadline ended it.</summary>
    private static async Task<T> AtDoorAsync<T>(string cause, ValueTask<T> waits)
    {
        try
        {
            return await waits.ConfigureAwait(false);
        }
        catch (OperationCanceledException e)
        {
            e.Data["cause"] = cause;
            throw;
        }
    }
}
