using System.Collections.Immutable;
using System.IO.Pipelines;

namespace Mapvolt.Engine;

/// <summary>
/// The encoded picture, in native memory of the maps share. The caller disposes it after sending.
/// Abstract so that the Engine owns the implementation and the memory behind it.
/// </summary>
public abstract class MapResult : IDisposable
{
    public abstract string ContentType { get; }
    public abstract long Length { get; }
    public abstract ImmutableArray<(string Stage, double Milliseconds)> Timings { get; }
    public abstract int FeatureCount { get; }

    /// <summary>
    /// Rows missing from the picture because their shape cannot be drawn, such as one with a coordinate that is not a
    /// number. Only layers with such rows, bottom first. Empty: nothing is missing.
    /// </summary>
    public abstract ImmutableArray<(string Layer, int Rows)> SkippedRows { get; }

    public abstract ValueTask CopyToAsync(PipeWriter output, CancellationToken ct);

    public abstract void Dispose();
}
