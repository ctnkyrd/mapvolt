using System.Reflection;
using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The moments of a switch that no load test reaches: between the snapshot and the reader of one request, an old loop
/// that fails or never ends, and a next configuration that must not become active.
/// </summary>
public sealed class SwitchEdgeTests
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(10);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Runs an action when a module takes the headers of its answer: that is right after it took its snapshot.</summary>
    public class AnswerHook : DispatchProxy
    {
        private IHttpResponseFeature _inner = null!;
        private Action? _once;

        public static IHttpResponseFeature Around(IHttpResponseFeature inner, Action once)
        {
            var made = Create<IHttpResponseFeature, AnswerHook>();
            ((AnswerHook)(object)made)._inner = inner;
            ((AnswerHook)(object)made)._once = once;
            return made;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            if (method!.Name == "get_Headers")
            {
                Interlocked.Exchange(ref _once, null)?.Invoke();
            }
            return method.Invoke(_inner, arguments);
        }
    }

    [Theory]
    [InlineData("/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:roads&COUNT=10")]
    [InlineData(
        "/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=roads&STYLES=&CRS=EPSG:3857&BBOX=3200000,4800000,3300000,4900000&WIDTH=8&HEIGHT=8&FORMAT=image/png"
    )]
    public async Task A_request_reads_from_the_configuration_of_its_snapshot_when_the_switch_comes_right_after_it(
        string path
    )
    {
        LiveConfigurations all = null!;
        Action? hook = null;
        await using var host = await AccessHost.StartAsync(
            app =>
            {
                all = app.Services.GetRequiredService<LiveConfigurations>();
                app.Use(next =>
                    context =>
                    {
                        if (hook is { } once)
                        {
                            var answer = context.Features.GetRequiredFeature<IHttpResponseFeature>();
                            context.Features.Set(AnswerHook.Around(answer, once));
                        }
                        return next(context);
                    }
                );
            },
            withKeys: false
        );
        var (old, oldReads) = await ReadableAsync(1);
        var (next, nextReads) = await ReadableAsync(2);
        all.Switch(old.Live);
        await all.UntilSettledAsync(Ct);
        var switched = false;
        hook = () =>
        {
            all.Switch(next.Live);
            switched = true;
        };

        var answer = await host.GetAsync(path);

        Assert.True(switched);
        Assert.Equal((200, "1"), (answer.Status, answer.Revision));
        Assert.Equal((1, 0), (oldReads(), nextReads()));
        hook = null;
        Assert.Equal("2", (await host.GetAsync(path)).Revision);
        Assert.Equal((1, 1), (oldReads(), nextReads()));

        async Task<(FakeConfiguration, Func<int>)> ReadableAsync(long revision)
        {
            var one = await FakeConfiguration.CreateAsync(revision);
            one.Live.State.Activate(host.Open() with { Revision = revision });
            var reads = 0;
            one.Read = _ =>
            {
                Interlocked.Increment(ref reads);
                return SilentRig.Answers();
            };
            return (one, () => Volatile.Read(ref reads));
        }
    }

    private static LiveConfigurations All(FakeConfiguration first, CapturedLog log, TimeProvider? clock = null) =>
        new(first.Live, new HostOptions(), new LoggerFactory([log]).CreateLogger<LiveConfigurations>(), clock);

    /// <summary>
    /// The old loop asks a source that raised a doubt, and the answer is there at the moment when the loop has to stop. So
    /// nothing in the round waits any more and could notice it: the loop itself has to.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_old_loop_whose_answer_comes_with_the_switch_says_and_changes_nothing(bool isUnexpected)
    {
        var (oldLog, log) = (new CapturedLog(), new CapturedLog());
        var first = await FakeConfiguration.CreateAsync(1, log: new LoggerFactory([oldLog]));
        var next = await FakeConfiguration.CreateAsync(2);
        var (all, before) = (All(first, log), first.Live.State.Current);
        first.Live.State.SourceSilent("city");
        first.Inspect = (layer, unused) =>
        {
            all.Switch(next.Live);
            _ = first.Live.Loop!.StopAsync(Ct); // the switch asks for it on another thread; this makes it exact
            return isUnexpected
                ? Task.FromException<LayerFacts>(new ObjectDisposedException("connections"))
                : LoopRig.Silent(layer);
        };

        await all.StartAsync(Ct);
        await LoopRig.UntilAsync(() => all.Active == next.Live, "the switch");
        await all.UntilSettledAsync(Ct).WaitAsync(_limit, Ct);

        Assert.Single(first.Asked);
        Assert.Same(before, first.Live.State.Current);
        Assert.Empty(FakeConfiguration.AfterLoad(oldLog));
        await all.StopAsync(Ct);
        await all.DisposeAsync();
        Assert.Empty(log.Lines);
    }

    [Fact]
    public async Task An_old_source_that_never_answers_its_loop_holds_nothing_up()
    {
        var log = new CapturedLog();
        var first = await FakeConfiguration.CreateAsync(1, off: ["lakes"]);
        var all = All(first, log, new ManualClock()); // it stands still, so no limit ends the wait
        var asked = new TaskCompletionSource();
        first.Inspect = (layer, unused) =>
        {
            asked.TrySetResult();
            return LoopRig.Hangs(layer);
        };
        await all.StartAsync(Ct);
        await asked.Task.WaitAsync(_limit, Ct);

        all.Switch((await FakeConfiguration.CreateAsync(2)).Live);
        await all.UntilSettledAsync(Ct).WaitAsync(_limit, Ct);
        Assert.Equal(1, first.Disposals);
        Assert.Empty(log.Lines);
        await all.DisposeAsync();
    }

    [Fact]
    public async Task What_is_or_was_active_cannot_be_switched_to_and_a_stopping_server_does_not_switch()
    {
        var first = await FakeConfiguration.CreateAsync(1);
        var all = All(first, new CapturedLog());
        var (next, like) = (await FakeConfiguration.CreateAsync(2), await FakeConfiguration.CreateAsync(2));

        Assert.Throws<InvalidOperationException>(() => all.Switch(first.Live));
        Assert.Same(first.Live, all.Active);
        all.Switch(next.Live);
        await all.UntilSettledAsync(Ct).WaitAsync(_limit, Ct);
        Assert.Throws<InvalidOperationException>(() => all.Switch(first.Live)); // its connections are closed
        Assert.Throws<InvalidOperationException>(() => all.Switch(like.Live)); // the number tells them apart
        await all.StopAsync(Ct);
        var third = await FakeConfiguration.CreateAsync(3);
        Assert.Throws<InvalidOperationException>(() => all.Switch(third.Live));

        Assert.Same(next.Live, all.Active);
        Assert.True(next.Live.TryEnter() && third.Live.TryEnter());
        await all.DisposeAsync();
        Assert.Equal((1, 1, 0), (first.Disposals, next.Disposals, third.Disposals));
    }

    private sealed class Pool(Exception? fails) : IVectorSources, IAsyncDisposable
    {
        public int Disposed { get; private set; }

        public IVectorSource Get(string name) => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            Disposed++;
            return fails is null ? default : ValueTask.FromException(fails);
        }
    }

    [Fact]
    public async Task Every_pool_is_closed_also_after_one_that_fails_and_the_first_error_is_thrown()
    {
        var first = new IOException("first");
        Pool[] pools = [new(null), new(first), new(new IOException("second")), new(null)];
        var text = string.Concat(
            Enumerable.Range(0, 4).Select(i => $"  s{i}: {{ type: postgis, connection: \"env:X\" }}\n")
        );
        var document = ConfigurationDocument.Parse($"version: 1\nsources:\n{text}").Document!;
        var set = SourceSet.Create(document, stored: true, "revision 1", source => pools[source.Name[1] - '0']);

        Assert.Same(first, await Record.ExceptionAsync(async () => await set.DisposeAsync()));

        Assert.All(pools, pool => Assert.Equal(1, pool.Disposed));
    }
}
