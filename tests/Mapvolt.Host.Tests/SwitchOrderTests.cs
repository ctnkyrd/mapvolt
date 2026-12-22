using System.Collections.Immutable;
using Mapvolt.Core;
using Mapvolt.Projection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mapvolt.Host.Tests;

/// <summary>Two orders of steps that no request can show: inside the switch, and at the end of a compile.</summary>
public sealed class SwitchOrderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The new configuration is active before the old one lets nobody in. In the other order a request looks for one that
    /// lets it in, and keeps a core busy meanwhile. The moment is short, so other threads look all the time.
    /// </summary>
    [Fact]
    public async Task The_active_configuration_always_lets_requests_in()
    {
        const int Switches = 100_000;
        var like = (await FakeConfiguration.CreateAsync(1)).Live;
        await using var all = new LiveConfigurations(like, new HostOptions(), NullLogger<LiveConfigurations>.Instance);
        var (over, seen) = (false, 0);
        var watchers = Enumerable
            .Range(0, 3)
            .Select(_ => Task.Factory.StartNew(Watch, TaskCreationOptions.LongRunning))
            .ToArray();

        for (var i = 0; i < Switches; i++)
        {
            var state = new ServerState();
            state.Activate(like.State.Current! with { Revision = 2 + i });
            await all.UntilSettledAsync(Ct);
            all.Switch(new(like.Document, state, like.Renderer, like.Features, null, new NoConnections()));
        }
        Volatile.Write(ref over, true);
        await Task.WhenAll(watchers);

        Assert.Equal(0, seen);

        void Watch()
        {
            while (!Volatile.Read(ref over))
            {
                var active = all.Active;
                if (active.IsRetired && ReferenceEquals(active, all.Active))
                {
                    Interlocked.Increment(ref seen);
                }
            }
        }
    }

    private sealed class NoConnections : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => default;
    }

    /// <summary>
    /// The compile connects the system of each table after all questions, and looks at its token before each one, not after
    /// the last. A loop that is stopped there gets a whole result, and it has to notice the stop itself.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the control: without the stop the layer comes back
    public async Task A_compile_that_ends_when_the_loop_has_to_stop_says_and_changes_nothing(bool stops)
    {
        var log = new CapturedLog();
        var one = await FakeConfiguration.CreateAsync(1, off: ["lakes"]);
        one.Inspect = (layer, _) => LoopRig.Fits(layer);
        var life = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
        life.NotifyStarted();
        SnapshotLoader loop = null!;
        var connected = new TaskCompletionSource();
        var told = 0; // the lines of the load come first, and they are no result of the round
        var projection = new HookedProjection(() =>
        {
            told = log.Lines.Length;
            if (stops)
            {
                _ = loop.StopAsync(Ct);
            }
            connected.SetResult(); // a second time would throw: it is the last step only if there is one table to ask
        });
        loop = new SnapshotLoader(
            one.Live.Document,
            "m.yaml",
            one.Sources,
            projection,
            one.Live.State,
            new Outcome(),
            Secrets.None,
            life,
            new LoggerFactory([log]).CreateLogger<SnapshotLoader>(),
            TextWriter.Null,
            SnapshotLoader.RetryEvery
        );
        loop.Adopt(["lakes"], []);
        var before = one.Live.State.Current;

        await loop.StartAsync(Ct);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        if (!stops)
        {
            await LoopRig.UntilAsync(() => one.Live.State.Current != before, "the layer is back");
        }
        await loop.StopAsync(Ct); // ends after the round

        Assert.Equal(stops, ReferenceEquals(before, one.Live.State.Current));
        Assert.Equal(stops, log.Lines.Length == told);
    }

    private sealed class HookedProjection(Action connected) : IProjection
    {
        private readonly ClosedFormProjection _inner = new();

        public Crs Resolve(string id) => _inner.Resolve(id);

        public Crs Connect(Crs table, Box? extent, ImmutableArray<Crs> others)
        {
            var crs = _inner.Connect(table, extent, others);
            connected();
            return crs;
        }

        public PixelBatch ToPixels(
            ICpuSlot slot,
            GeometryBatch batch,
            Crs from,
            MapView view,
            float thinning,
            IMemoryLease memory
        ) => throw new NotSupportedException();

        public int Transform(ICpuSlot slot, Crs from, Crs to, Span<double> xy) => _inner.Transform(slot, from, to, xy);

        public Box? TransformBounds(ICpuSlot slot, Crs from, Crs to, Box box) =>
            _inner.TransformBounds(slot, from, to, box);
    }
}
