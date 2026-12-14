using System.Collections.Concurrent;
using System.Diagnostics;
using Mapvolt.Core;
using Mapvolt.Render;
using static Mapvolt.Engine.Tests.World;

namespace Mapvolt.Engine.Tests;

/// <summary>
/// Several maps on 24 MB. Each one is a <see cref="Guest"/> with its own source, so a test decides when it reads. The
/// Engine books the memory of a map before its call returns, so <see cref="Held"/> says at once who got in.
/// </summary>
internal sealed class Scene(int slots = 8, TimeSpan? patience = null, long heavyPixels = 500_000) : IAsyncDisposable
{
    /// <summary>Longer than every deadline that a test waits for.</summary>
    private static readonly TimeSpan _longest = TimeSpan.FromSeconds(45);

    private readonly List<Guest> _guests = [];
    private readonly List<IDisposable> _others = [];
    private readonly Hooks _hooks = new();
    private World? _world;

    public World World =>
        _world ??= new World(
            slots,
            container: 100_000_000,
            new MapRules { HeavyPixels = heavyPixels, Patience = patience ?? TimeSpan.FromSeconds(30) },
            _hooks,
            _hooks
        );

    /// <summary>Runs in the slot when a layer begins to be drawn.</summary>
    public Action<IMemoryLease>? OnDraw
    {
        set => _hooks.OnDraw = value;
    }

    /// <summary>Runs in the slot before the picture is written.</summary>
    public Action? OnEncode
    {
        set => _hooks.OnEncode = value;
    }

    public long Held => World.Budget.BytesHeld(MemoryShare.Maps);

    public static LimitSettings Limits(double seconds) =>
        new(TimeSpan.FromSeconds(seconds), 2_000_000, 128L << 20, 10_000, null);

    /// <summary>The pixels of an open map and the 4 MB of its admission (section 8 of the specification).</summary>
    public static long AtTheStart(int side) => 8L * side * side + (4L << 20);

    public Guest Guest(string name, int side, double deadline = 30)
    {
        var guest = new Guest(World, name, side, deadline);
        _guests.Add(guest);
        return guest;
    }

    /// <summary>Memory of the share that somebody else holds.</summary>
    public IDisposable Take(long bytes)
    {
        var lease = World.Budget.TryOpen(MemoryShare.Maps, bytes);
        Assert.NotNull(lease);
        _others.Add(lease);
        return lease;
    }

    /// <summary>Somebody else leaves only this much.</summary>
    public IDisposable LeaveFree(long bytes) => Take(World.Budget.ShareSize(MemoryShare.Maps) - Held - bytes);

    /// <summary>The condition must become true by itself. The time is only the end of a broken run.</summary>
    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > _longest)
            {
                Assert.Fail($"Waited {_longest.TotalSeconds} seconds in vain: {what}.");
            }
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }

    public static async Task WithinAsync(Task task, string what)
    {
        try
        {
            await task.WaitAsync(_longest, TestContext.Current.CancellationToken);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"Waited {_longest.TotalSeconds} seconds in vain: {what}.");
        }
    }

    /// <summary>Ends what a failed test has left, so that it fails with its own message and not with a hanging run.</summary>
    public async ValueTask DisposeAsync()
    {
        _others.ForEach(other => other.Dispose());
        await Task.WhenAll(_guests.Select(guest => guest.ClearAsync()));
        _world?.Dispose();
    }

    private sealed class Hooks : IRasterizer, IImageEncoder
    {
        private readonly SkiaRasterizer _skia = new();
        private readonly RawEncoder _raw = new();

        public Action<IMemoryLease>? OnDraw { get; set; }
        public Action? OnEncode { get; set; }
        public string ContentType => _raw.ContentType;

        public ILayerPainter Begin(
            ICpuSlot slot,
            Picture target,
            CompiledStyle style,
            bool polygonsOverlap,
            IMemoryLease memory
        )
        {
            OnDraw?.Invoke(memory);
            return _skia.Begin(slot, target, style, polygonsOverlap, memory);
        }

        public void Encode(Picture picture, bool opaque, System.Buffers.IBufferWriter<byte> output)
        {
            OnEncode?.Invoke();
            _raw.Encode(picture, opaque, output);
        }
    }
}

/// <summary>One map of 40 parcels and its client.</summary>
internal sealed class Guest
{
    private static readonly Rgba _red = new(200, 40, 40, 255);
    private static readonly Row[] _parcels = Parcels(40, extent: 60);
    private static readonly ConcurrentDictionary<int, Task<byte[]>> _alone = new();

    private readonly World _world;
    private readonly int _side;
    private readonly double _deadline;
    private readonly TaskCompletionSource _reads = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _goes = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _client = new();
    private Task<MapResult>? _map;

    public Guest(World world, string name, int side, double deadline)
    {
        (_world, Name, _side, _deadline) = (world, name, side, deadline);
        Source = world.Add(name);
        Source[name] = _parcels;
        _goes.SetResult();
        Source.BeforeChunk = async (_, ct) =>
        {
            _reads.TrySetResult();
            await _goes.Task.WaitAsync(ct);
        };
    }

    public string Name { get; }
    public FakeSource Source { get; }
    public Stopwatch Clock { get; } = new();
    public Task<MapResult> Map => _map ?? throw new InvalidOperationException($"{Name} has not arrived yet.");
    public bool HasRead => _reads.Task.IsCompleted;

    /// <summary>Stops before it reads its rows, with all its memory, until <see cref="Go"/>.</summary>
    public Guest Hold()
    {
        _goes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return this;
    }

    public void Go() => _goes.TrySetResult();

    /// <summary>The map is in, or in its line, when this returns.</summary>
    public Guest Arrive()
    {
        _world.Limits = Scene.Limits(_deadline);
        _map = _world.Renderer.RenderAsync(_world.Snapshot, RequestOf(Name, _side), _client.Token).AsTask();
        Clock.Start(); // after it stands in the line, so what this clock says has passed there as well
        return this;
    }

    /// <summary>From here on nobody who comes later may get in before it.</summary>
    public Task QuarterIsOverAsync() =>
        Scene.UntilAsync(() => Clock.Elapsed > TimeSpan.FromSeconds(_deadline / 4), "time should pass");

    public void Leave() => _client.Cancel();

    /// <summary>Waits until the map holds its memory and reads. Fails with the end of the map if that comes first.</summary>
    public async Task GetsInAsync()
    {
        await Scene.WithinAsync(Task.WhenAny(_reads.Task, Map), $"map {Name} should get in");
        if (!HasRead)
        {
            Assert.Fail($"Map {Name} should get in, but it ended {Describe(await ErrorOrNullAsync())}");
        }
    }

    /// <summary>The map must be the same as on an idle server.</summary>
    public async Task PictureAsync()
    {
        await Scene.WithinAsync(Task.WhenAny(Map), $"map {Name} should end");
        if (await ErrorOrNullAsync() is { } error)
        {
            Assert.Fail($"Map {Name} should get its picture, but it ended {Describe(error)}");
        }
        using var result = await Map;
        Assert.Equal(await _alone.GetOrAdd(_side, AloneAsync), await BytesOf(result));
    }

    public async Task<MapvoltException> BusyAsync()
    {
        var error = await ErrorOrNullAsync();
        Assert.True(error is MapvoltException { Kind: ErrorKind.Busy }, $"Map {Name} ended {Describe(error)}");
        return (MapvoltException)error!;
    }

    public async Task GoneAsync()
    {
        var error = await ErrorOrNullAsync();
        Assert.True(error is OperationCanceledException, $"Nobody wants map {Name}, and it ended {Describe(error)}");
        Assert.Equal(_client.Token, ((OperationCanceledException)error!).CancellationToken);
    }

    public async Task ClearAsync()
    {
        await _client.CancelAsync();
        if (_map is not null)
        {
            await Task.WhenAny(_map, Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None));
            if (_map.IsCompletedSuccessfully)
            {
                (await _map).Dispose();
            }
        }
        _client.Dispose();
    }

    private static string Describe(Exception? error) =>
        error is null ? "with a picture" : $"with {error.GetType().Name}: {error.Message}";

    private async Task<Exception?> ErrorOrNullAsync()
    {
        await Scene.WithinAsync(Task.WhenAny(Map), $"map {Name} should end");
        try
        {
            await Map;
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    private static MapRequest RequestOf(string name, int side) =>
        Request(side, side, Layer(name, Style(Rule(_red)), name));

    private static async Task<byte[]> AloneAsync(int side)
    {
        using var world = new World();
        world.Add("alone")["alone"] = _parcels;
        var bytes = await world.BytesAsync(RequestOf("alone", side));
        Assert.True(bytes.Distinct().Count() > 2, "The picture is empty, so it proves nothing.");
        return bytes;
    }
}
