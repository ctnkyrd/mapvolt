using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>What a job needs and shares with all others.</summary>
internal sealed record MapParts(
    IVectorSources Sources,
    IProjection Projection,
    IRasterizer Rasterizer,
    IImageEncoder Encoder,
    CpuSlots Slots,
    MapRules Rules
);

/// <summary>
/// One map from its query to the encoded picture. Two tasks run at once: one reads chunks and never holds a slot,
/// the other decodes and draws and holds a slot only while there is something to do.
/// </summary>
/// <remarks>
/// Who returns what, in every case (success, error, cancel): the reader hands each chunk over through the channel,
/// and whoever takes it out disposes it. What is still in the channel at the end is disposed in <see cref="RunAsync"/>
/// after the reader has ended. Shapes belong to their <see cref="WaitingLayer"/>, and all layers are disposed there as
/// well. The reader has ended before <see cref="RunAsync"/> returns, but its connection may not have: a source that
/// gave up a call because its database does not answer closes the connection later, and says so with
/// <see cref="IMemoryLease.BlocksMayStay"/>.
/// </remarks>
internal sealed class MapJob : IDisposable
{
    private readonly MapParts _parts;
    private readonly MapRequest _request;
    private readonly LimitSettings _limits;
    private readonly MapMemory _memory;
    private readonly ImmutableArray<LayerPlan> _plans;
    private readonly StageClock _clock;
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _ct;

    // Bounded by memory: the reader asks for room before each chunk.
    private readonly Channel<(int Layer, RawChunk Chunk)> _chunks = Channel.CreateUnbounded<(int, RawChunk)>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true }
    );

    private readonly WaitingLayer?[] _waiting;
    private readonly int[] _nextSequence;
    private readonly bool[] _complete;
    private readonly RowCount _rows;

    private CpuSlots.SlotRental? _slot;
    private CpuSlots.HeavyPermit? _heavy;
    private NativePicture? _picture;
    private long _waitingBytes;
    private int _drawn;
    private bool _begun;

    /// <param name="heavy">The permit, if the map has one already. The job returns it.</param>
    public MapJob(
        MapParts parts,
        MapRequest request,
        LimitSettings limits,
        MapMemory memory,
        ImmutableArray<LayerPlan> plans,
        RowCount rows,
        CpuSlots.HeavyPermit? heavy,
        StageClock clock,
        CancellationToken ct
    )
    {
        _parts = parts;
        _request = request;
        _limits = limits;
        _memory = memory;
        _plans = plans;
        _rows = rows;
        _heavy = heavy;
        _clock = clock;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ct = _stop.Token;
        _waiting = new WaitingLayer?[plans.Length];
        _nextSequence = new int[plans.Length];
        _complete = [.. plans.Select(plan => plan.Query is null)];
    }

    /// <summary>The encoded picture, in blocks of the pixel lease.</summary>
    public async Task<NativeWriter> RunAsync()
    {
        var reading = Task.Run(ReadAsync, CancellationToken.None);
        try
        {
            await DecodeAndDrawAsync().ConfigureAwait(false);
            await reading.ConfigureAwait(false);
            return await EncodeAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // If reading failed, that is the reason, and the cancellation only its consequence.
            await StopAsync(reading).ConfigureAwait(false);
            if (reading.IsFaulted)
            {
                await reading.ConfigureAwait(false);
            }
            throw;
        }
        finally
        {
            await StopAsync(reading).ConfigureAwait(false);
            while (_chunks.Reader.TryRead(out var left))
            {
                left.Chunk.Dispose();
            }
            foreach (var layer in _waiting)
            {
                layer?.Dispose();
            }
            _picture?.Dispose();
            ReturnSlot();
        }
    }

    public void Dispose()
    {
        _heavy?.Dispose();
        _stop.Dispose();
    }

    private async Task StopAsync(Task reading)
    {
        if (!reading.IsCompleted)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }
        await reading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    // ---- reading, without a slot

    /// <summary>
    /// One query batch per source with all its layers. Sources are read one after the other: a map never asks for a
    /// second connection while it holds one.
    /// </summary>
    private async Task ReadAsync()
    {
        try
        {
            var bySource = Enumerable
                .Range(0, _plans.Length)
                .Where(i => _plans[i].Query is not null)
                .GroupBy(i => _plans[i].Layer.Layer.Definition.Source, StringComparer.Ordinal);
            foreach (var group in bySource)
            {
                await ReadAsync(_parts.Sources.Get(group.Key), [.. group]).ConfigureAwait(false);
            }
            _chunks.Writer.Complete();
        }
        catch (Exception e)
        {
            _chunks.Writer.Complete(e);
            await _stop.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task ReadAsync(IVectorSource source, ImmutableArray<int> layers)
    {
        LayerQuery[] queries = [.. layers.Select(i => _plans[i].Query!)];
        var chunks = source.ReadAsync(queries, _memory.Rows, _ct).GetAsyncEnumerator(_ct);
        await using (chunks.ConfigureAwait(false))
        {
            while (true)
            {
                // Also if the source asks for its blocks itself: no chunk is read without room for it.
                await _memory.Rows.GrowAsync(MapRules.ChunkBytes, _ct).ConfigureAwait(false);
                bool found;
                using (_clock.Measure(Stage.Fetch))
                {
                    found = await chunks.MoveNextAsync().ConfigureAwait(false);
                }
                if (!found)
                {
                    return;
                }
                _memory.Rows.WorkBegins(); // until the chunk is decoded and everything it completes is drawn
                var chunk = chunks.Current;
                if ((uint)chunk.Layer >= (uint)layers.Length)
                {
                    chunk.Dispose();
                    throw new InvalidOperationException("The source returned a chunk of an unknown layer.");
                }
                _chunks.Writer.TryWrite((layers[chunk.Layer], chunk)); // never refused before Complete
            }
        }
    }

    // ---- work in a slot

    private async Task DecodeAndDrawAsync()
    {
        await DrawCompleteLayersAsync().ConfigureAwait(false);
        while (true)
        {
            if (!_chunks.Reader.TryRead(out var next))
            {
                ReturnSlot();
                if (!await _chunks.Reader.WaitToReadAsync(_ct).ConfigureAwait(false))
                {
                    break;
                }
                continue;
            }
            var (layer, chunk) = next;
            try
            {
                Count(layer, chunk);
                await TakeSlotAsync().ConfigureAwait(false);
                Decode(layer, chunk);
                await DrawCompleteLayersAsync().ConfigureAwait(false);
            }
            finally
            {
                chunk.Dispose();
                _memory.Rows.WorkEnds();
            }
        }
        if (_drawn < _plans.Length)
        {
            // A map without its last rows would look complete.
            throw new InvalidOperationException("The source ended before the last chunk of a layer.");
        }
    }

    private void Count(int layer, RawChunk chunk)
    {
        _ct.ThrowIfCancellationRequested();
        if (_complete[layer] || chunk.Sequence != _nextSequence[layer])
        {
            throw new InvalidOperationException("The source returned chunks out of sequence.");
        }
        _nextSequence[layer]++;
        _rows.Add(layer, chunk.Count);
        if (_rows.Total > _limits.LiveRows)
        {
            throw Texts.Rows(Name(_rows.Largest), _limits.LiveRows);
        }
        if (_heavy is null && _rows.Total > _parts.Rules.HeavyRows)
        {
            // Never waits: this map already holds a connection and rows that others may need.
            _heavy = _parts.Slots.TryEnterHeavy();
        }
    }

    private void Decode(int layer, RawChunk chunk)
    {
        var memory = _memory.Rows;
        var isLast = chunk.IsLast;
        var waiting = _waiting[layer] ??= new WaitingLayer();
        GeometryBatch geometry;
        using (_clock.Measure(Stage.Decode))
        {
            (geometry, var skipped) = _parts
                .Sources.Get(_plans[layer].Layer.Layer.Definition.Source)
                .Decode(chunk, memory);
            _rows.Skip(layer, skipped);
        }
        using (geometry)
        {
            var items = memory.Rent(geometry.FeatureCount * Marshal.SizeOf<DrawItem>());
            PixelBatch? pixels = null;
            int count;
            try
            {
                count = FillItems(layer, chunk, geometry, waiting.NextBatch, items);
                chunk.Dispose();
                pixels = ToPixels(layer, geometry);
                if (pixels.Kinds.Length != geometry.FeatureCount)
                {
                    throw new InvalidOperationException("The projection returned a different number of features.");
                }
                _rows.Skip(layer, RowsLost(geometry, pixels));
            }
            catch
            {
                items.Dispose();
                pixels?.Dispose();
                throw;
            }
            _waitingBytes -= waiting.Bytes;
            using (_clock.Measure(Stage.Sort))
            {
                waiting.Add(pixels, items, count);
            }
            _waitingBytes += waiting.Bytes;
        }
        if (_waitingBytes > _limits.WaitingBytes)
        {
            throw Texts.WaitingRows(Name(layer), _rows.Of(layer), _limits.WaitingBytes);
        }
        _complete[layer] = isLast;
    }

    private PixelBatch ToPixels(int layer, GeometryBatch geometry)
    {
        using (_clock.Measure(Stage.Project))
        {
            try
            {
                return _parts.Projection.ToPixels(
                    _slot!,
                    geometry,
                    _plans[layer].Layer.Layer.Facts.Crs,
                    _request.View,
                    MapRules.Thinning,
                    _memory.Rows
                );
            }
            catch (MapvoltException reason) when (reason.Kind == ErrorKind.InvalidParameter)
            {
                throw Texts.Incomplete(Name(layer), _request.View.Crs, reason);
            }
        }
    }

    /// <summary>
    /// The projection leaves a shape empty if it has no place on the map, for example beyond a pole. A row with
    /// several shapes counts once; they follow each other.
    /// </summary>
    private static int RowsLost(GeometryBatch geometry, PixelBatch pixels)
    {
        var before = geometry.Kinds;
        var after = pixels.Kinds;
        var rows = geometry.SourceRow;
        var count = 0;
        var last = -1;
        for (var feature = 0; feature < before.Length; feature++)
        {
            if (after[feature] == GeometryKind.Empty && before[feature] != GeometryKind.Empty && rows[feature] != last)
            {
                last = rows[feature];
                count++;
            }
        }
        return count;
    }

    private int FillItems(int layer, RawChunk chunk, GeometryBatch geometry, int batch, INativeBlock block)
    {
        var items = MemoryMarshal.Cast<byte, DrawItem>(block.Span);
        var rules = geometry.Rules;
        var kinds = geometry.Kinds;
        var rows = geometry.SourceRow;
        var keys = chunk.Keys;
        var known = _plans[layer].Layer.Style.Rules.Length;
        var count = 0;
        for (var feature = 0; feature < kinds.Length; feature++)
        {
            if (kinds[feature] == GeometryKind.Empty)
            {
                continue;
            }
            if ((uint)rules[feature] >= (uint)known)
            {
                throw new InvalidOperationException("The source returned a row without a rule of the style.");
            }
            items[count++] = new DrawItem(keys[rows[feature]], rules[feature], batch, feature);
        }
        return count;
    }

    /// <summary>Bottom first. A layer waits for its own last row and for all layers below it.</summary>
    private async Task DrawCompleteLayersAsync()
    {
        while (_drawn < _plans.Length && _complete[_drawn])
        {
            if (_waiting[_drawn] is { } rows)
            {
                _picture ??= CreatePicture();
                await DrawAsync(_plans[_drawn], rows).ConfigureAwait(false);
                _waitingBytes -= rows.Bytes;
                rows.Dispose();
                _waiting[_drawn] = null;
            }
            _drawn++;
        }
    }

    private async Task DrawAsync(LayerPlan plan, WaitingLayer rows)
    {
        var overlap = plan.Layer.Layer.Facts.PolygonsOverlap ?? true;
        ILayerPainter painter;
        using (_clock.Measure(Stage.Draw))
        {
            painter = _parts.Rasterizer.Begin(_slot!, _picture!, plan.Layer.Style, overlap, _memory.Pixels);
        }
        try
        {
            if (plan.HasCasing)
            {
                await DrawAsync(painter, rows, plan, DrawPass.Casing).ConfigureAwait(false);
            }
            await DrawAsync(painter, rows, plan, DrawPass.Main).ConfigureAwait(false);
        }
        finally
        {
            using (_clock.Measure(Stage.Draw))
            {
                painter.Dispose();
            }
        }
    }

    private async Task DrawAsync(ILayerPainter painter, WaitingLayer rows, LayerPlan plan, DrawPass pass)
    {
        var style = plan.Layer.Style;
        using var walk = rows.Start(_memory.Rows, new DrawingCost(_request.View.Size, plan.Reach));
        while (MoveNext())
        {
            // Only the main pass fills.
            var bytes = walk.HasLarge && pass == DrawPass.Main ? FillMemory.Of(walk.Current, rows.Batches, style) : 0;
            using (bytes > 0 ? await BookAsync(bytes).ConfigureAwait(false) : null)
            using (_clock.Measure(Stage.Draw))
            {
                painter.Draw(_slot!, rows.Batches, walk.Current, pass, _ct);
            }
            if (_parts.Slots.Waiting > 0 && _slot!.Held > MapRules.LongestTurn)
            {
                // Others wait: let them in between two pieces and queue up again.
                ReturnSlot();
                await TakeSlotAsync(Timeout.InfiniteTimeSpan).ConfigureAwait(false);
            }
        }

        bool MoveNext()
        {
            _ct.ThrowIfCancellationRequested();
            using (_clock.Measure(Stage.Sort))
            {
                return walk.MoveNext();
            }
        }
    }

    /// <summary>
    /// Books memory that Skia will take for the layer that is drawn now. This map holds rows already, so it waits
    /// only for as long as for a slot, also in the heavy class, and gives its slot back meanwhile.
    /// </summary>
    private async ValueTask<IDisposable> BookAsync(long bytes)
    {
        var memory = _memory.Rows;
        if (memory.TryBook(bytes) is { } atOnce)
        {
            return atOnce;
        }
        // By content, so a polygon that can never fit gets the same answer whatever others do at the moment.
        if (_waitingBytes + bytes > memory.Most || memory.IsTooLarge(bytes))
        {
            throw Limit();
        }
        ReturnSlot();
        var booking = await memory.BookAsync(bytes, _parts.Rules.Patience, _ct).ConfigureAwait(false);
        if (booking is null)
        {
            // It would have fitted alone when it asked, so others are the reason, whatever the reader took meanwhile.
            throw Texts.Busy("memory for a polygon");
        }
        try
        {
            await TakeSlotAsync(Timeout.InfiniteTimeSpan).ConfigureAwait(false);
            return booking;
        }
        catch
        {
            booking.Dispose();
            throw;
        }

        MapvoltException Limit() => Texts.WaitingRows(Name(_drawn), _rows.Of(_drawn), memory.Most);
    }

    private async Task<NativeWriter> EncodeAsync()
    {
        _ct.ThrowIfCancellationRequested();
        await TakeSlotAsync().ConfigureAwait(false);
        _picture ??= CreatePicture();
        var bytes = new NativeWriter(_memory.Pixels, _ct);
        try
        {
            using (_clock.Measure(Stage.Encode))
            {
                _parts.Encoder.Encode(_picture, IsOpaque, bytes);
            }
            bytes.Finish();
            return bytes;
        }
        catch
        {
            bytes.Dispose();
            throw;
        }
    }

    private bool IsOpaque => !_request.Transparent && _request.Background.A == 255;

    private NativePicture CreatePicture() =>
        NativePicture.Create(_request.View, _request.Transparent ? null : _request.Background, _memory.Pixels);

    private Task TakeSlotAsync() => TakeSlotAsync(_heavy is null ? _parts.Rules.Patience : Timeout.InfiniteTimeSpan);

    private async Task TakeSlotAsync(TimeSpan patience)
    {
        if (_slot is null)
        {
            TimeSpan? left = _heavy is null ? null : _clock.Left;
            _slot = await _parts.Slots.RentAsync(patience, begins: !_begun, _ct, left).ConfigureAwait(false);
            _begun = true;
        }
    }

    private void ReturnSlot()
    {
        _slot?.Dispose();
        _slot = null;
    }

    private string Name(int layer) => _plans[layer].Layer.Layer.Definition.Name;
}

/// <summary>Rows read so far. Written by the working task, read by the reader when the work has come to rest.</summary>
internal sealed class RowCount(int layers)
{
    private readonly int[] _rows = new int[layers];
    private readonly int[] _skipped = new int[layers];
    private long _total;

    public long Total => Interlocked.Read(ref _total);

    public int Largest => Array.IndexOf(_rows, _rows.Max());

    /// <summary>The layer read last.</summary>
    public int Current { get; private set; }

    public void Add(int layer, int rows)
    {
        Current = layer;
        _rows[layer] += rows;
        Interlocked.Add(ref _total, rows);
    }

    public int Of(int layer) => _rows[layer];

    /// <summary>Rows that were read and cannot be drawn.</summary>
    public void Skip(int layer, int rows) => _skipped[layer] += rows;

    public int SkippedOf(int layer) => _skipped[layer];
}
