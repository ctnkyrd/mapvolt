using System.Collections.Concurrent;
using System.Diagnostics;
using Mapvolt.Core;
using static Mapvolt.Engine.Tests.World;

namespace Mapvolt.Engine.Tests;

/// <summary>Maps of all sizes, clients that leave and short deadlines, all at once on 24 MB.</summary>
public sealed class AdmissionLoadTests(ITestOutputHelper output)
{
    private static readonly Rgba _red = new(200, 40, 40, 255);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public enum Leak
    {
        Memory,
        BlockOfAMap,
        Permit,
        Slot,
    }

    [Fact]
    public async Task Ten_thousand_maps_on_a_small_share_all_end()
    {
        await using var scene = new Scene(slots: 4, TimeSpan.FromSeconds(2), heavyPixels: 200_000);

        var ends = await RunAsync(scene, 10_000);

        scene.World.AssertIdle();
        Assert.Equal(10_000, ends.Values.Sum());
        Assert.DoesNotContain(ends.Keys, end => end.StartsWith("wrong", StringComparison.Ordinal));
        string[] needed = ["left", "deadline", "busy", .. _kinds[..5].Select(kind => $"picture of {kind.Name}")];
        Assert.All(needed, end => Assert.True(ends.ContainsKey(end), $"No map ended with: {end}"));
        var report = scene.World.Budget.Load.TakeReport();
        var refused = ends["busy"] + ends.GetValueOrDefault("deadline, counted as refused");
        Assert.StartsWith($"{refused} maps refused as busy", report, StringComparison.Ordinal); // each one once
    }

    /// <summary>The test above must see a loss of one piece in the middle of many maps. Here a fake keeps one.</summary>
    [Theory]
    [InlineData(Leak.Memory)]
    [InlineData(Leak.BlockOfAMap)]
    [InlineData(Leak.Permit)]
    [InlineData(Leak.Slot)]
    public async Task One_piece_that_is_lost_is_seen(Leak leak)
    {
        await using var scene = new Scene(slots: 4, TimeSpan.FromSeconds(2), heavyPixels: 200_000);
        var world = scene.World;
        var layers = 0;
        var kept = new ConcurrentBag<object>();
        scene.OnDraw = memory =>
        {
            if (Interlocked.Increment(ref layers) < 50 || !kept.IsEmpty)
            {
                return;
            }
            object? piece = leak switch
            {
                Leak.Memory => world.Budget.TryOpen(MemoryShare.Maps, 1_000),
                Leak.BlockOfAMap => memory.Rent(1_000),
                Leak.Permit => world.Slots.TryEnterHeavy(),
                _ => SlotOrNull(world.Slots),
            };
            if (piece is not null)
            {
                kept.Add(piece);
            }
        };

        await RunAsync(scene, 500);

        Assert.NotEmpty(kept);
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(world.AssertIdle);
        foreach (var piece in kept)
        {
            ((IDisposable)piece).Dispose();
        }
        world.AssertIdle(); // and it was the only one
    }

    private static CpuSlots.SlotRental? SlotOrNull(CpuSlots slots)
    {
        var slot = slots.RentAsync(TimeSpan.Zero, begins: false, CancellationToken.None).AsTask();
        return slot.ContinueWith(task => task.IsCompletedSuccessfully ? task.Result : null, TaskScheduler.Default)
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>1 MB each, and not visible.</summary>
    private static readonly Row[] _lines =
    [
        .. Enumerable.Range(0, 3).Select(i => new Row((UInt128)(1_000 + i), 0, GeometryKind.Line, new double[1 << 17])),
    ];

    private static readonly (string Name, int Side, int Share, Row[] Rows)[] _kinds =
    [
        ("small", 64, 8, Parcels(40, extent: 60)),
        ("many", 128, 4, Parcels(3_000, extent: 120)),
        ("growing", 64, 2, [.. Parcels(40, extent: 60), .. _lines]), // needs 7.9 MB for its rows and starts with 4.2
        ("heavy", 700, 3, Parcels(40, extent: 60)), // 8.1 MB
        ("heaviest", 1_320, 1, Parcels(40, extent: 60)), // 18.1 MB
        ("broken", 64, 1, Parcels(3_000, extent: 60)),
        ("rows", 64, 1, Parcels(6_000, extent: 60)),
    ];

    private async Task<ConcurrentDictionary<string, int>> RunAsync(Scene scene, int maps)
    {
        var world = scene.World;
        using var idle = new World { Limits = Scene.Limits(60) };
        Dictionary<string, (MapRequest Request, byte[]? Picture)> known = [];
        foreach (var (name, side, _, rows) in _kinds)
        {
            world.Add(name)[name] = rows;
            idle.Add(name)[name] = rows;
            var request = Request(side, side, Layer(name, Style(Rule(_red)), name));
            known[name] = (request, name is "broken" or "rows" ? null : await idle.BytesAsync(request));
        }
        world.Add("broken").BeforeChunk = (chunk, _) =>
            chunk == 1
                ? throw new MapvoltException(ErrorKind.SourceUnavailable, "The database does not answer.")
                : ValueTask.CompletedTask;
        world.Limits = Scene.Limits(30) with { LiveRows = 5_000 };
        var patient = world.Snapshot;
        string[] mix = [.. _kinds.SelectMany(kind => Enumerable.Repeat(kind.Name, kind.Share))];
        var ends = new ConcurrentDictionary<string, int>();
        var clock = Stopwatch.StartNew();

        await Parallel.ForEachAsync(
            Enumerable.Range(0, maps),
            new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = Ct },
            async (i, _) =>
            {
                var random = new Random(i);
                var end = await EndOfAsync(mix[random.Next(mix.Length)], random);
                ends.AddOrUpdate(end, 1, (_, count) => count + 1);
            }
        );

        output.WriteLine($"{clock.Elapsed.TotalSeconds:0.0} s");
        output.WriteLine(string.Join("\n", ends.OrderBy(end => end.Key).Select(end => $"{end.Value, 6} {end.Key}")));
        return ends;

        async Task<string> EndOfAsync(string name, Random random)
        {
            var (request, picture) = known[name];
            using var client = new CancellationTokenSource();
            var snapshot = patient;
            var isShort = false;
            switch (random.Next(6))
            {
                case 0:
                    client.CancelAfter(TimeSpan.FromMicroseconds(random.Next(40_000)));
                    break;
                case 1:
                    isShort = true;
                    var limits = patient.Server.Limits with
                    {
                        Deadline = TimeSpan.FromMilliseconds(random.Next(1, 40)),
                    };
                    snapshot = patient with { Server = patient.Server with { Limits = limits } };
                    break;
            }
            try
            {
                using var result = await world.Renderer.RenderAsync(snapshot, request, client.Token);
                if (random.Next(10) == 0)
                {
                    await Task.Delay(random.Next(1, 5), Ct); // a slow client holds its answer
                }
                return (await BytesOf(result)).AsSpan().SequenceEqual(picture)
                    ? $"picture of {name}"
                    : $"wrong picture of {name}";
            }
            catch (OperationCanceledException e) when (e.CancellationToken == client.Token)
            {
                return client.IsCancellationRequested ? "left" : $"wrong end of {name}: cancelled by nobody";
            }
            catch (MapvoltException e)
            {
                return (e.Kind, name) switch
                {
                    (ErrorKind.Busy, _) when e.Message == "The server is busy." => "busy",
                    (ErrorKind.Busy, _) when isShort && e.Message.StartsWith("The map was not finished") => e.Data[
                        "cause"
                    ]
                        is null
                        ? "deadline"
                        : "deadline, counted as refused",
                    (ErrorKind.SourceUnavailable, "broken") => "error of the source",
                    (ErrorKind.LimitReached, "rows") => "limit of rows",
                    _ => $"wrong end of {name}: {e.Message}", // also a long deadline that ended: somebody hung
                };
            }
            catch (InvalidOperationException e) // a debug build says so when a map loses a block
            {
                return $"wrong end of {name}: {e.Message}";
            }
        }
    }
}
