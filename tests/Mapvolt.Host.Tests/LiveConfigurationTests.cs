using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The count of requests that decides when a replaced configuration may be closed, and what the count costs a request.
/// </summary>
[Collection(nameof(HostAlone))]
public sealed class LiveConfigurationTests
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(10);

    private static LiveConfigurations All(FakeConfiguration first) =>
        new(first.Live, new HostOptions(), NullLogger<LiveConfigurations>.Instance);

    [Theory]
    [InlineData("10s", 35)]
    [InlineData("7s", 26)]
    public async Task The_longest_reads_are_three_deadlines_and_five_seconds(string deadline, int seconds)
    {
        var one = await FakeConfiguration.CreateAsync(1, deadline: int.Parse(deadline[..^1]));

        Assert.Equal(TimeSpan.FromSeconds(seconds), one.Live.LongestReads);
    }

    [Fact]
    public async Task Nobody_enters_a_retired_configuration_and_it_waits_for_those_inside()
    {
        var one = await FakeConfiguration.CreateAsync(1);
        Assert.True(one.Live.TryEnter());
        Assert.True(one.Live.TryEnter());

        var left = one.Live.Retire();

        Assert.False(one.Live.TryEnter());
        one.Live.Leave();
        Assert.False(one.Live.TryEnter());
        await SilentRig.SettleAsync();
        Assert.False(left.IsCompleted);
        one.Live.Leave();
        await left.WaitAsync(_limit, TestContext.Current.CancellationToken);
        Assert.False(one.Live.TryEnter());

        await one.Live.DisposeAsync();
        await one.Live.DisposeAsync();
        Assert.Equal((1, true), (one.Disposals, one.Live.State.IsClosed));
    }

    /// <summary>A holder of a configuration that knows whether it was closed.</summary>
    private sealed class Guarded : IAsyncDisposable
    {
        public Guarded(LiveConfiguration like) =>
            Live = new(like.Document, new ServerState(), like.Renderer, like.Features, null, this);

        public LiveConfiguration Live { get; }
        public int Closed;

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Closed);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Each_is_closed_once_and_never_with_a_request_inside()
    {
        const int Threads = 8,
            Rounds = 100_000;
        var like = (await FakeConfiguration.CreateAsync(1)).Live;
        var active = new Guarded(like);
        var over = false;
        long entered = 0;
        var requests = Enumerable
            .Range(0, Threads)
            .Select(_ =>
                Task.Factory.StartNew(
                    () =>
                    {
                        var mine = 0L;
                        while (!Volatile.Read(ref over))
                        {
                            var one = Volatile.Read(ref active);
                            if (!one.Live.TryEnter())
                            {
                                Thread.Yield();
                                continue; // replaced meanwhile
                            }
                            var before = Volatile.Read(ref one.Closed);
                            Thread.SpinWait(5);
                            var after = Volatile.Read(ref one.Closed);
                            one.Live.Leave();
                            Assert.Equal((0, 0), (before, after));
                            mine++;
                        }
                        Interlocked.Add(ref entered, mine);
                    },
                    TaskCreationOptions.LongRunning
                )
            )
            .ToArray();

        for (var round = 0; round < Rounds; round++)
        {
            var old = active;
            Volatile.Write(ref active, new Guarded(like));
            var left = old.Live.Retire();
            Assert.True(SpinWait.SpinUntil(() => left.IsCompleted, _limit), $"Round {round}: a request never left.");
            await old.Live.DisposeAsync();
            Assert.Equal(1, old.Closed);
        }
        Volatile.Write(ref over, true);

        await Task.WhenAll(requests);
        Assert.True(entered > Rounds, $"Only {entered} requests met {Rounds} configurations.");
    }

    [Fact]
    public async Task A_request_that_fails_has_left_too()
    {
        RequestDelegate[] failures =
        [
            _ => throw new InvalidOperationException("at once"),
            async _ =>
            {
                await Task.Yield();
                throw new InvalidOperationException("later");
            },
            _ => Task.FromCanceled(new CancellationToken(canceled: true)),
        ];
        foreach (var failure in failures)
        {
            var one = await FakeConfiguration.CreateAsync(1);
            var wrapped = All(one).Wrap(failure);

            Assert.NotNull(await Record.ExceptionAsync(() => wrapped(new DefaultHttpContext())));

            await one.Live.Retire().WaitAsync(_limit, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>The bytes per request [target] that the step around every request may allocate.</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 256)]
    public async Task The_step_around_a_request_allocates_next_to_nothing(bool waits, int most)
    {
        const int Requests = 10_000;
        var context = new DefaultHttpContext();
        TaskCompletionSource? answer = null;
        RequestDelegate handler = waits ? _ => (answer = new TaskCompletionSource()).Task : _ => Task.CompletedTask;
        var wrapped = All(await FakeConfiguration.CreateAsync(1)).Wrap(handler);

        var more = await Task.Run(() =>
        {
            Measure(wrapped);
            Measure(handler);
            return Enumerable.Range(0, 7).Select(_ => Measure(wrapped) - Measure(handler)).Order().ElementAt(3);
        });

        Assert.True(more <= most, $"{more:0.0} bytes more per request, the limit is {most}.");

        // All on this thread: the answer goes on where it is completed.
        double Measure(RequestDelegate step)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < Requests; i++)
            {
                var work = step(context);
                answer?.SetResult();
                if (!work.IsCompletedSuccessfully)
                {
                    throw new InvalidOperationException("The request did not end on this thread.");
                }
            }
            return (GC.GetAllocatedBytesForCurrentThread() - before) / (double)Requests;
        }
    }
}
