using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>
/// The native memory of the server: 40% of the container, divided into maps 60%, features 20% and the overview
/// builder 20%. The shares are walls, none can borrow from another.
/// </summary>
public sealed class MemoryBudget : IMemoryBudget
{
    /// <summary>The picture and one layer, 4 bytes each.</summary>
    internal const int BytesPerPixel = 8;

    /// <summary>Covers the work on one chunk, because a chunk is closed at 1 MB.</summary>
    internal const long WorkBytes = 4L << 20;

    private const long RowsBesideLargestPicture = 32_000_000; // about 250,000 waiting parcels
    private const int LargestSide = 4096;
    private const int SideStep = 64;

    private readonly Gate _maps;
    private readonly Gate _features;
    private readonly Gate _builder;

    public MemoryBudget()
        : this(ContainerLimit()) { }

    /// <param name="containerLimit">Memory of the container, or of the machine, in bytes.</param>
    public MemoryBudget(long containerLimit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(containerLimit, 1);
        var native = containerLimit / 5 * 2;
        _maps = new Gate(native / 5 * 3);
        _features = new Gate(native / 5);
        _builder = new Gate(native / 5);
        PictureSide = SideFor(_maps.Size);
    }

    /// <summary>The announced width and height of a picture, from the maps share.</summary>
    public int PictureSide { get; }

    /// <summary>The announced side with the setting of the document. The setting can only make it smaller.</summary>
    public int PictureSideFor(LimitSettings limits) => Math.Min(PictureSide, limits.PictureSide ?? PictureSide);

    public long ShareSize(MemoryShare share) => Of(share).Size;

    /// <summary>Bytes that open leases hold, including what they hold in reserve. Zero when the server is idle.</summary>
    public long BytesHeld(MemoryShare share) => Of(share).Used;

    /// <summary>Bytes of native memory that are allocated now, all shares together. Zero when the server is idle.</summary>
    public long BytesInUse => Counter.LiveBytes;

    /// <summary>Blocks that were never given back. Anything but zero is a bug; their bytes stay counted.</summary>
    public long LostBlocks => Counter.LostBuffers;

    internal NativeBufferCounter Counter { get; } = new();

    /// <summary>Refused maps by cause, and what the maps share is used for.</summary>
    public ServerLoad Load { get; } = new();

    public IMemoryLease? TryOpen(MemoryShare share, long minimumBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minimumBytes);
        var gate = Of(share);
        return gate.TryTake(minimumBytes)
            ? new MemoryLease(gate, Counter, minimumBytes, gate.Size, Texts.Memory)
            : null;
    }

    /// <summary>
    /// The admission of a map: pixels and work memory in one step, so two maps cannot each hold half of what they
    /// need. Null: not free within <paramref name="patience"/>.
    /// </summary>
    /// <param name="yields">How long others may pass while this map does not fit.</param>
    internal async ValueTask<MapMemory?> OpenMapAsync(
        long pixels,
        long waitingBytes,
        Func<long, MapvoltException> limitReached,
        TimeSpan patience,
        TimeSpan yields,
        CancellationToken ct
    )
    {
        var pixelBytes = pixels * BytesPerPixel;
        if (!await _maps.TakeAsync(pixelBytes + WorkBytes, patience, ct, yields: yields).ConfigureAwait(false))
        {
            return null;
        }
        var pixelLease = new MemoryLease(_maps, Counter, pixelBytes, long.MaxValue, limitReached, load: Load);
        var rows = new MemoryLease(
            _maps,
            Counter,
            WorkBytes,
            WorkBytes + waitingBytes,
            limitReached,
            MemoryLease.RoomForDecoding,
            load: Load,
            kind: BookingKind.Rows
        )
        {
            Sibling = pixelLease,
        };
        return new MapMemory(pixelLease, rows);
    }

    /// <summary>The most bytes that one page of features may have: half of its share.</summary>
    internal long LargestPage => _features.Size / 2;

    /// <summary>
    /// The admission of a page, or of a count. Null: not free within <paramref name="patience"/>. The lease may grow to
    /// the whole share and never waits for that.
    /// </summary>
    /// <param name="first">Booked at once. On a small server half of the share, so that two always fit.</param>
    internal async ValueTask<MemoryLease?> OpenFeaturesAsync(long first, TimeSpan patience, CancellationToken ct)
    {
        first = Math.Min(first, LargestPage);
        return await _features.TakeAsync(first, patience, ct).ConfigureAwait(false)
            ? new MemoryLease(_features, Counter, first, _features.Size, _ => Texts.Memory(_features.Size))
            : null;
    }

    internal bool FitsAlone(long pixels) => pixels * BytesPerPixel + WorkBytes <= _maps.Size;

    /// <summary>
    /// The memory of the container. The runtime reports the limit of the managed heap instead once there is one,
    /// and the host sets one (40%), so the number is scaled back. Without the setting the runtime takes 75% of a
    /// container for itself, and all shares are a quarter smaller than they could be.
    /// </summary>
    internal static long ContainerLimit()
    {
        var available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var percent = GC.GetConfigurationVariables().TryGetValue("GCHeapHardLimitPercent", out var value)
            ? Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)
            : 0;
        return percent is > 0 and < 100 ? (long)(available * 100.0 / percent) : available;
    }

    /// <summary>The largest multiple of 64, at most 4,096, whose pixels leave 32 MB for rows.</summary>
    private static int SideFor(long maps)
    {
        var side = LargestSide;
        while (side > SideStep && (long)side * side * BytesPerPixel + RowsBesideLargestPicture > maps)
        {
            side -= SideStep;
        }
        return side;
    }

    private Gate Of(MemoryShare share) =>
        share switch
        {
            MemoryShare.Maps => _maps,
            MemoryShare.Features => _features,
            MemoryShare.Builder => _builder,
            _ => throw new ArgumentOutOfRangeException(nameof(share), share, null),
        };
}

/// <summary>
/// The memory of one map in two leases. The pixels have their own, so that rows read ahead cannot use up the space
/// of a layer that was promised at admission.
/// </summary>
internal sealed record MapMemory(MemoryLease Pixels, MemoryLease Rows);
