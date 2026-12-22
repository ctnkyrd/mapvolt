using System.Collections.Concurrent;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Mapvolt.Core;

namespace Mapvolt.Host;

/// <summary>
/// Tells <see cref="ServerState"/> which sources answer. It watches what really happens to a source: a read or an
/// inspection that ends with <c>SourceUnavailable</c> marks that source down, and an answer from it marks it up.
/// A map that reads nothing, for example because all its layers are out of scale, says nothing. No query is added,
/// and the host needs no SQL for it. Only <c>SourceUnavailable</c> counts for the health: a limit or a timeout is not
/// an outage.
/// </summary>
/// <remarks>
/// Each outcome is an answer, a doubt, or neither. An answer is a chunk, the end of a read, facts, a refusal of a table
/// by an inspection, or any error that carries an SQLSTATE: the database itself spoke. A doubt is
/// <c>SourceUnavailable</c> without an SQLSTATE, or a read that was cancelled without a first chunk after at least
/// <paramref name="patience"/>. A full pool and a client that leaves early are neither. A source that the loop has
/// refused has its reads ended here, before they begin; its inspections still go through, because they are the
/// questions that can end the refusal.
/// </remarks>
/// <param name="patience">How long a read waits for its first chunk before its cancellation is a doubt; null: 5 s.</param>
internal sealed class ObservedSources(
    IVectorSources inner,
    ServerState state,
    TimeSpan? patience = null,
    TimeProvider? time = null
) : IVectorSources
{
    private static readonly TimeSpan DefaultPatience = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, ObservedSource> _known = new(StringComparer.Ordinal);
    private readonly TimeSpan _patience = patience ?? DefaultPatience;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public IVectorSource Get(string name) =>
        _known.TryGetValue(name, out var known)
            ? known
            : _known.GetOrAdd(name, _ => new ObservedSource(name, inner.Get(name), state, _patience, _time));

    /// <summary>The database itself answered with an error: its inner exception is a driver error with an SQLSTATE.</summary>
    public static bool HasSqlState(MapvoltException error) =>
        error.InnerException is DbException { SqlState: { Length: > 0 } };
}

internal sealed class ObservedSource(
    string name,
    IVectorSource inner,
    ServerState state,
    TimeSpan patience,
    TimeProvider time
) : IVectorSource
{
    public async ValueTask<LayerFacts> InspectAsync(LayerDefinition layer, CancellationToken ct)
    {
        try
        {
            var facts = await inner.InspectAsync(layer, ct).ConfigureAwait(false);
            state.SourceWorked(name);
            state.SourceAnswered(name);
            return facts;
        }
        catch (MapvoltException error)
        {
            Judge(error, isInspection: true);
            throw;
        }
    }

    public async IAsyncEnumerable<RawChunk> ReadAsync(
        IReadOnlyList<LayerQuery> queries,
        IMemoryLease memory,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        // Before any await, so that the wait counts from the call. The check comes before the read itself.
        var began = time.GetTimestamp();
        if (state.IsClosed)
        {
            throw LiveConfigurations.Closed();
        }
        if (state.IsRefused(name))
        {
            throw Refusal(queries[0]);
        }

        await using var chunks = inner.ReadAsync(queries, memory, ct).GetAsyncEnumerator(ct);
        var gotChunk = false;
        while (true)
        {
            bool found;
            try
            {
                found = await chunks.MoveNextAsync().ConfigureAwait(false);
            }
            catch (MapvoltException error)
            {
                Judge(error, isInspection: false);
                throw;
            }
            catch (ObjectDisposedException) when (state.IsClosed)
            {
                // It began just before the connections were closed, and got none. That says nothing about the source.
                throw LiveConfigurations.Closed();
            }
            catch (OperationCanceledException)
                when (!gotChunk && ct.IsCancellationRequested && time.GetElapsedTime(began) >= patience)
            {
                // A silent database ends a read only at its deadline, cancelled. A client that leaves early is no doubt.
                state.SourceSilent(name);
                throw;
            }
            // The first chunk, or the end of an empty answer, shows that the database answered.
            gotChunk = true;
            state.SourceWorked(name);
            state.SourceAnswered(name);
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

    /// <summary>What an error says about the source, for the health and for the loop.</summary>
    private void Judge(MapvoltException error, bool isInspection)
    {
        // The table of one layer, not the source, is at fault. The loop inspects that layer again.
        if (!isInspection && error.StaleLayer is { } layer)
        {
            state.LayerStale(layer);
            if (ObservedSources.HasSqlState(error))
            {
                state.SourceAnswered(name);
            }
            return;
        }

        if (error.Kind == ErrorKind.SourceUnavailable)
        {
            state.SourceFailed(name);
        }

        if (ObservedSources.HasSqlState(error) || (isInspection && error.Kind == ErrorKind.InvalidParameter))
        {
            state.SourceAnswered(name);
        }
        else if (error.Kind == ErrorKind.SourceUnavailable)
        {
            state.SourceSilent(name);
        }
    }

    /// <summary>No inner exception: nothing for the log, so no line for each tile of a refused source.</summary>
    private MapvoltException Refusal(LayerQuery first)
    {
        var layer = first.Layer.Definition.Name;
        var text =
            first.Purpose == QueryPurpose.Map
                ? $"Layer {layer} cannot be drawn now, so no map was drawn. Source {name} cannot be read at the moment. Try again later, or ask without this layer."
                : $"Layer {layer} cannot be read now. Source {name} cannot be read at the moment. Try again later.";
        return new MapvoltException(ErrorKind.SourceUnavailable, text);
    }
}
