using System.Collections.Frozen;
using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis;

/// <summary>All PostGIS sources of one document, with one connection pool each. Opens no connection by itself.</summary>
public sealed class PostGisSources : IVectorSources, IAsyncDisposable
{
    private readonly FrozenDictionary<string, PostGisSource> _sources;

    /// <param name="definitions">The sources of the document.</param>
    /// <param name="resolve">
    /// Gives the connection text for <c>env:NAME</c> or <c>file:/path</c>, null if there is none.
    /// See <see cref="ConnectionReference.Resolve"/>.
    /// </param>
    /// <param name="projection">Knows the coordinate systems that a table may have.</param>
    /// <param name="limits">Time, connections and sizes.</param>
    /// <param name="time">The clock of the rule that stops a refusal from being reported again and again. Null: the system's.</param>
    /// <exception cref="MapvoltException"><c>InvalidParameter</c>: a reference has no value or cannot be read as a connection text.</exception>
    public PostGisSources(
        IEnumerable<SourceDefinition> definitions,
        Func<string, string?> resolve,
        IProjection projection,
        PostGisLimits limits,
        TimeProvider? time = null
    )
    {
        _sources = definitions.ToFrozenDictionary(
            definition => definition.Name,
            definition => new PostGisSource(definition, resolve, projection, limits, time),
            StringComparer.Ordinal
        );
    }

    public IVectorSource Get(string name) =>
        _sources.TryGetValue(name, out var source)
            ? source
            : throw new MapvoltException(ErrorKind.InvalidParameter, $"There is no source with the name {name}.");

    public async ValueTask DisposeAsync()
    {
        foreach (var source in _sources.Values)
        {
            await source.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ends when the sources are closed and no read of them holds a connection any more, also not one that was cancelled
    /// while its database was silent. <see cref="DisposeAsync"/> does not wait for those. It never fails.
    /// </summary>
    public Task EndedAsync() => Task.WhenAll(_sources.Values.Select(source => source.EndedAsync()));
}
