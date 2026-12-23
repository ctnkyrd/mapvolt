using System.Collections.Frozen;
using Mapvolt.Config;
using Mapvolt.Engine;

namespace Mapvolt.Host;

/// <summary>
/// Everything that belongs to one document. Built whole, then never changed. It counts the requests that are inside, so
/// that its connections can be closed after the last one.
/// </summary>
/// <param name="sources">The connections of the document. They are closed with the configuration.</param>
/// <param name="ended">What <see cref="EndedAsync"/> waits for. Null: no read can outlive the closing.</param>
internal sealed class LiveConfiguration(
    ConfigurationDocument document,
    ServerState state,
    IMapRenderer renderer,
    FeatureReader features,
    SnapshotLoader? loop,
    IAsyncDisposable sources,
    FrozenDictionary<string, string>? connections = null,
    Func<Task>? ended = null
) : IAsyncDisposable
{
    private readonly TaskCompletionSource _left = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The requests inside. Retire adds int.MinValue once, so the count is negative from then on, and exactly
    // int.MinValue when nobody is inside any more.
    private int _inside;
    private int _disposed;

    public ConfigurationDocument Document => document;

    /// <summary>Its snapshots, its doubts and its refusals.</summary>
    public ServerState State => state;

    /// <summary>
    /// The connection text of each source that has one, by the name of the source: the very text that its pool uses. Only
    /// for comparing and searching. Never put one into a line, an answer or an exception.
    /// </summary>
    public FrozenDictionary<string, string> Connections { get; } =
        connections ?? FrozenDictionary<string, string>.Empty;

    public IMapRenderer Renderer => renderer;

    public FeatureReader Features => features;

    /// <summary>Null if there is nothing to compile.</summary>
    public SnapshotLoader? Loop => loop;

    /// <summary>
    /// The longest that requests keep a replaced configuration open. A map or a page reads in a few steps with a deadline
    /// each. A client that takes its answer slowly stays longer, but needs no connection for that. Only a filter with many
    /// boxes can read longer: its next read is refused.
    /// </summary>
    public TimeSpan LongestReads { get; } = 3 * document.Server.Limits.Deadline + TimeSpan.FromSeconds(5);

    public bool IsRetired => Volatile.Read(ref _inside) < 0;

    /// <summary>A request begins. False: this configuration was replaced, and the request has not entered.</summary>
    public bool TryEnter()
    {
        if (Interlocked.Increment(ref _inside) > 0)
        {
            return true;
        }
        Leave();
        return false;
    }

    /// <summary>Once for each <see cref="TryEnter"/> that was true.</summary>
    public void Leave()
    {
        if (Interlocked.Decrement(ref _inside) == int.MinValue)
        {
            _left.TrySetResult();
        }
    }

    /// <summary>Nobody enters any more. Ends when the last request has left. Call it once.</summary>
    public Task Retire()
    {
        if (Interlocked.Add(ref _inside, int.MinValue) == int.MinValue)
        {
            _left.TrySetResult();
        }
        return _left.Task;
    }

    /// <summary>Closes the connections. A read that begins later is refused, and one that runs may go on to its end.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            state.Close(); // first, so that a read that fails on a closed pool knows why
            await sources.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// After <see cref="DisposeAsync"/>: ends when no read holds a connection any more, also not one whose request has left
    /// while the database was silent.
    /// </summary>
    public Task EndedAsync() => ended?.Invoke() ?? Task.CompletedTask;
}
