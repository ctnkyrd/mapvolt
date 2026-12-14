using Mapvolt.Core;

namespace Mapvolt.Projection.Tests;

/// <summary>A decoded batch on arrays. Features, parts, rings, then numbers x0, y0, x1, y1 ...</summary>
internal sealed class TestBatch : GeometryBatch
{
    private readonly List<GeometryKind> _kinds = [];
    private readonly List<int> _firstPart = [0];
    private readonly List<int> _firstRing = [0];
    private readonly List<int> _firstVertex = [0];
    private readonly List<double> _xy = [];

    public TestBatch Add(GeometryKind kind, params double[][][] parts)
    {
        foreach (var part in parts)
        {
            foreach (var ring in part)
            {
                _xy.AddRange(ring);
                _firstVertex.Add(_xy.Count / 2);
            }

            _firstRing.Add(_firstVertex.Count - 1);
        }

        _kinds.Add(kind);
        _firstPart.Add(_firstRing.Count - 1);
        return this;
    }

    public override int FeatureCount => _kinds.Count;
    public override ReadOnlySpan<int> SourceRow => Enumerable.Range(0, _kinds.Count).ToArray();
    public override ReadOnlySpan<GeometryKind> Kinds => _kinds.ToArray();
    public override ReadOnlySpan<int> Rules => new int[_kinds.Count];
    public override ReadOnlySpan<int> FirstPart => _firstPart.ToArray();
    public override ReadOnlySpan<int> FirstRing => _firstRing.ToArray();
    public override ReadOnlySpan<int> FirstVertex => _firstVertex.ToArray();
    public override ReadOnlySpan<double> Xy => _xy.ToArray();

    public override void Dispose() { }
}
