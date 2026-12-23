using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Mapvolt.Config;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis;

namespace Mapvolt.Host;

/// <summary>
/// The pools of one document, one for each source. In a stored revision, a source whose connection has no value or cannot
/// be read is a source that is down.
/// </summary>
internal sealed class SourceSet : IVectorSources, IAsyncDisposable
{
    private readonly Dictionary<string, IVectorSources> _pools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UnconnectedSource> _unconnected = new(StringComparer.Ordinal);

    private SourceSet() { }

    /// <param name="stored">The document is a stored revision, which somebody accepted before.</param>
    /// <param name="label">What the lines of a refusal begin with.</param>
    /// <param name="open">Opens the pool of one source, without a connection to its database.</param>
    /// <exception cref="StartupRefusedException">
    /// Not <paramref name="stored"/>: one line for each source without a usable connection.
    /// </exception>
    public static SourceSet Create(
        ConfigurationDocument document,
        bool stored,
        string label,
        Func<SourceDefinition, IVectorSources> open
    )
    {
        var set = new SourceSet();
        var refused = new List<string>();
        try
        {
            foreach (var source in document.Sources)
            {
                try
                {
                    set._pools.Add(source.Name, open(source));
                }
                catch (MapvoltException error) when (error.Kind == ErrorKind.InvalidParameter)
                {
                    if (stored)
                    {
                        const string Restart =
                            "After the change, restart the server, unless it is the file of a new source: plan and apply read that one again.";
                        set._unconnected.Add(source.Name, new UnconnectedSource($"{error.Message} {Restart}"));
                    }
                    else
                    {
                        refused.Add($"{label}: {error.Message}");
                    }
                }
            }
            return refused.Count == 0 ? set : throw new StartupRefusedException([.. refused]);
        }
        catch
        {
            _ = set.DisposeAsync().AsTask(); // no pool was used yet, so this ends before the call returns
            throw;
        }
    }

    /// <summary>What is wrong with each source that has no usable connection. Its layers all fail with this text.</summary>
    public IEnumerable<string> Unusable => _unconnected.Values.Select(source => source.Message);

    public IVectorSource Get(string name) =>
        _unconnected.TryGetValue(name, out var down) ? down
        : _pools.TryGetValue(name, out var pool) ? pool.Get(name)
        : throw new MapvoltException(ErrorKind.InvalidParameter, $"There is no source with the name {name}.");

    /// <summary>
    /// Ends when the pools are closed and no read holds a connection any more, see <see cref="PostGisSources.EndedAsync"/>.
    /// </summary>
    public Task EndedAsync() => Task.WhenAll(_pools.Values.OfType<PostGisSources>().Select(pool => pool.EndedAsync()));

    /// <summary>Closes every pool, also after one that fails, and then throws the first error.</summary>
    public async ValueTask DisposeAsync()
    {
        ExceptionDispatchInfo? first = null;
        foreach (var pool in _pools.Values.OfType<IAsyncDisposable>())
        {
            try
            {
                await pool.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                first ??= ExceptionDispatchInfo.Capture(error);
            }
        }
        first?.Throw();
    }
}

/// <summary>A source without a usable connection. It answers as a source that is down, with what helps.</summary>
internal sealed class UnconnectedSource(string message) : IVectorSource
{
    public string Message => message;

    public ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct) =>
        ValueTask.FromException<LayerFacts>(Down());

    public async IAsyncEnumerable<RawChunk> ReadAsync(
        IReadOnlyList<LayerQuery> queries,
        IMemoryLease memory,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        await ValueTask.FromException(Down()); // at the first chunk, as a database that is away
        yield break;
    }

    public DecodeResult Decode(RawChunk chunk, IMemoryLease memory) =>
        throw new InvalidOperationException("A source without a connection reads nothing to decode.");

    public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) =>
        ValueTask.FromException<DataFingerprint?>(Down());

    private MapvoltException Down() => new(ErrorKind.SourceUnavailable, message);
}
