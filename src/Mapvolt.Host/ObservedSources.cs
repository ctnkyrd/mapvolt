using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Mapvolt.Core;

namespace Mapvolt.Host;

/// <summary>
/// Tells <see cref="ServerState"/> which sources answer. It watches what really happens to a source: a read or an
/// inspection that ends with <c>SourceUnavailable</c> marks that source down, and an answer from it marks it up.
/// A map that reads nothing, for example because all its layers are out of scale, says nothing. No query is added,
/// and the host needs no SQL for it. Only <c>SourceUnavailable</c> counts: a limit or a timeout is not an outage.
/// </summary>
internal sealed class ObservedSources(IVectorSources inner, ServerState state) : IVectorSources
{
    private readonly ConcurrentDictionary<string, ObservedSource> _known = new(StringComparer.Ordinal);

    public IVectorSource Get(string name) =>
        _known.TryGetValue(name, out var known)
            ? known
            : _known.GetOrAdd(name, _ => new ObservedSource(name, inner.Get(name), state));
}

internal sealed class ObservedSource(string name, IVectorSource inner, ServerState state) : IVectorSource
{
    public async ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct)
    {
        try
        {
            var facts = await inner.InspectAsync(layer, ct).ConfigureAwait(false);
            state.SourceWorked(name);
            return facts;
        }
        catch (MapvoltException error) when (error.Kind == ErrorKind.SourceUnavailable)
        {
            state.SourceFailed(name);
            throw;
        }
    }

    public async IAsyncEnumerable<RawChunk> ReadAsync(
        IReadOnlyList<LayerQuery> queries,
        IMemoryLease memory,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        await using var chunks = inner.ReadAsync(queries, memory, ct).GetAsyncEnumerator(ct);
        while (true)
        {
            bool found;
            try
            {
                found = await chunks.MoveNextAsync().ConfigureAwait(false);
            }
            catch (MapvoltException error) when (error.Kind == ErrorKind.SourceUnavailable)
            {
                state.SourceFailed(name);
                throw;
            }
            // The first chunk, or the end of an empty answer, shows that the database answered.
            state.SourceWorked(name);
            if (!found)
            {
                yield break;
            }
            yield return chunks.Current;
        }
    }

    public DecodeResult Decode(RawChunk chunk, IMemoryLease memory) => inner.Decode(chunk, memory);

    public ValueTask<DataFingerprint?> PollAsync(CompiledLayer layer, CancellationToken ct) =>
        inner.PollAsync(layer, ct);
}
