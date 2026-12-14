using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>The one entry of the Engine for the protocols.</summary>
public interface IMapRenderer
{
    ValueTask<MapResult> RenderAsync(Snapshot snapshot, MapRequest request, CancellationToken ct);
}
