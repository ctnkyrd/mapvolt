using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>Numbers of the design that are not in the document. Tests make them smaller.</summary>
internal sealed record MapRules
{
    public static readonly MapRules Default = new();

    /// <summary>A chunk is closed at 1 MB.</summary>
    public const long ChunkBytes = 1L << 20;

    /// <summary>Points are dropped if the outline moves by less than this, in pixels.</summary>
    public const float Thinning = 0.25f;

    /// <summary>[estimate] A map that others wait for gives its slot back after this time.</summary>
    public static readonly TimeSpan LongestTurn = TimeSpan.FromMilliseconds(100);

    /// <summary>The normal class waits this long for a slot, or for memory at admission.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Above this a map is in the heavy class from the start.</summary>
    public long HeavyPixels { get; init; } = 2_000_000;

    /// <summary>Above this a map joins the heavy class while it reads.</summary>
    public long HeavyRows { get; init; } = 250_000;
}

/// <summary>
/// Draws maps from live queries. One instance for each configuration. It owns neither the budget nor the slots;
/// the host disposes the slots after the last request.
/// </summary>
public sealed class MapRenderer : IMapRenderer
{
    private readonly MapParts _parts;
    private readonly MemoryBudget _budget;
    private readonly MapPlanner _planner;

    public MapRenderer(
        IVectorSources sources,
        IProjection projection,
        IRasterizer rasterizer,
        IImageEncoder encoder,
        MemoryBudget budget,
        CpuSlots slots
    )
        : this(sources, projection, rasterizer, encoder, budget, slots, MapRules.Default) { }

    internal MapRenderer(
        IVectorSources sources,
        IProjection projection,
        IRasterizer rasterizer,
        IImageEncoder encoder,
        MemoryBudget budget,
        CpuSlots slots,
        MapRules rules
    )
    {
        _parts = new MapParts(sources, projection, rasterizer, encoder, slots, rules);
        _budget = budget;
        _planner = new MapPlanner(projection);
    }

    public async ValueTask<MapResult> RenderAsync(Snapshot snapshot, MapRequest request, CancellationToken ct)
    {
        var limits = snapshot.Server.Limits;
        var size = request.View.Size;
        ArgumentOutOfRangeException.ThrowIfLessThan(size.Width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(size.Height, 1);
        var pixels = (long)size.Width * size.Height;
        if (!_budget.FitsAlone(pixels))
        {
            throw Texts.Picture(size, _budget.PictureSideFor(limits));
        }

        // The deadline covers everything from here: waiting, reading, drawing and encoding.
        using var deadline = new CancellationTokenSource(limits.Deadline);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var rows = new RowCount(request.Layers.Length);
        try
        {
            return await RenderAsync(request, limits, pixels, rows, both.Token).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The client has left. Whatever failed while stopping is of no interest to anybody.
            throw new OperationCanceledException(ct);
        }
        catch (Exception e) when (deadline.IsCancellationRequested && e is not MapvoltException)
        {
            // A large map will be too slow the next time as well, so its text does not ask to try again.
            var text =
                rows.Total > _parts.Rules.HeavyRows
                    ? Texts.DeadlineWithRows(limits.Deadline, rows.Total)
                    : Texts.Deadline(limits.Deadline);
            // Something else than the expected cancellation belongs into the log.
            throw e is OperationCanceledException ? text : new MapvoltException(text.Kind, text.Message, e);
        }
        catch (MapvoltException e)
        {
            _budget.Load.Count(e);
            throw;
        }
    }

    private async Task<MapResult> RenderAsync(
        MapRequest request,
        LimitSettings limits,
        long pixels,
        RowCount rows,
        CancellationToken ct
    )
    {
        var clock = new StageClock(limits.Deadline);
        var rules = _parts.Rules;

        var isHeavy = pixels > rules.HeavyPixels;
        CpuSlots.HeavyPermit? heavy = null;
        MapMemory? memory = null;
        try
        {
            // A heavy map waits here, before it holds memory or a connection, as long as the deadline allows.
            heavy = isHeavy ? await _parts.Slots.EnterHeavyAsync(limits.Deadline, ct).ConfigureAwait(false) : null;

            // At the door, maps that fit may pass a heavy one for a quarter of its time, after that nobody who comes
            // later. If the permit came late, they may for half of what is left, so that the map still gets its turn.
            var yields = Math.Min(limits.Deadline.Ticks / 4, clock.Left.Ticks / 2);
            memory = await _budget
                .OpenMapAsync(
                    pixels,
                    limits.WaitingBytes,
                    limit =>
                        Texts.WaitingRows(
                            request.Layers[rows.Current].Layer.Definition.Name,
                            rows.Of(rows.Current),
                            limit
                        ),
                    isHeavy ? Timeout.InfiniteTimeSpan : rules.Patience,
                    isHeavy ? TimeSpan.FromTicks(yields) : TimeSpan.Zero,
                    ct
                )
                .ConfigureAwait(false)
                ?? throw Texts.Busy("memory at the start");

            var plans = MapPlanner.NeedsSlot(request)
                ? await PlanInSlotAsync(request, isHeavy, clock, ct).ConfigureAwait(false)
                : Plan(request, null, clock);

            using var job = new MapJob(_parts, request, limits, memory, plans, rows, heavy, clock, ct);
            heavy = null; // the job returns it
            var bytes = await job.RunAsync().ConfigureAwait(false);
            try
            {
                memory.Rows.Dispose();
                memory.Pixels.Shrink();
                return new EncodedMap(
                    bytes,
                    memory.Pixels,
                    _parts.Encoder.ContentType,
                    clock.Result(),
                    (int)rows.Total,
                    [
                        .. request
                            .Layers.Select((layer, i) => (layer.Layer.Definition.Name, rows.SkippedOf(i)))
                            .Where(layer => layer.Item2 > 0),
                    ]
                );
            }
            catch
            {
                bytes.Dispose();
                throw;
            }
        }
        catch (OperationCanceledException) when (memory is null)
        {
            // The deadline ended before the map began. With the cause it is counted like the other refusals.
            var error = Texts.Deadline(limits.Deadline);
            error.Data["cause"] = isHeavy && heavy is null ? "heavy permit" : "memory at the start";
            throw error;
        }
        catch
        {
            memory?.Rows.Dispose();
            memory?.Pixels.Dispose();
            throw;
        }
        finally
        {
            heavy?.Dispose();
        }
    }

    private async Task<ImmutableArray<LayerPlan>> PlanInSlotAsync(
        MapRequest request,
        bool isHeavy,
        StageClock clock,
        CancellationToken ct
    )
    {
        var (patience, left) = isHeavy
            ? (Timeout.InfiniteTimeSpan, clock.Left)
            : (_parts.Rules.Patience, (TimeSpan?)null);
        using var slot = await _parts.Slots.RentAsync(patience, begins: true, ct, left).ConfigureAwait(false);
        return Plan(request, slot, clock);
    }

    private ImmutableArray<LayerPlan> Plan(MapRequest request, ICpuSlot? slot, StageClock clock)
    {
        using (clock.Measure(Stage.Plan))
        {
            return _planner.Plan(request, slot);
        }
    }
}
