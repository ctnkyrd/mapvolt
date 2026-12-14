using System.Runtime.InteropServices;
using Mapvolt.Core;

namespace Mapvolt.Engine;

/// <summary>
/// The rows of one layer that wait until its last row has come. The items of each chunk are sorted when the chunk
/// is decoded; drawing walks through all chunks at once in the final order, so no second copy of all items is needed.
/// </summary>
internal sealed class WaitingLayer : IDisposable
{
    /// <summary>Largest number of items in one call of the painter.</summary>
    public const int PieceLength = 1024;

    private readonly record struct Run(INativeBlock Items, int Count);

    private readonly List<PixelBatch> _batches = [];
    private readonly List<Run> _runs = [];
    private readonly ItemOrder _order;

    public WaitingLayer() => _order = new ItemOrder(_batches);

    public IReadOnlyList<PixelBatch> Batches => _batches;

    /// <summary>Bytes of shapes and items, counted by content. Independent of block sizes and of timing.</summary>
    public long Bytes { get; private set; }

    public int NextBatch => _batches.Count;

    /// <summary>Takes both over, also when it throws.</summary>
    public void Add(PixelBatch batch, INativeBlock items, int count)
    {
        _batches.Add(batch);
        _runs.Add(new Run(items, count));
        Bytes +=
            batch.Kinds.Length
            + 4L * (batch.FirstPart.Length + batch.FirstRing.Length + batch.FirstVertex.Length + batch.Xy.Length)
            + 24L * batch.Measures.Length
            + 32L * count;
        Items(_runs[^1]).Sort(_order);
    }

    /// <summary>Walks through all items in drawing order.</summary>
    public Walk Start(IMemoryLease memory, DrawingCost cost) => new(this, memory, cost);

    public void Dispose()
    {
        foreach (var batch in _batches)
        {
            batch.Dispose();
        }
        foreach (var run in _runs)
        {
            run.Items.Dispose();
        }
        _batches.Clear();
        _runs.Clear();
        Bytes = 0;
    }

    private static Span<DrawItem> Items(Run run) => MemoryMarshal.Cast<byte, DrawItem>(run.Items.Span)[..run.Count];

    /// <summary>Merges the sorted runs. A heap holds one entry per run, the smallest item on top.</summary>
    internal sealed class Walk : IDisposable
    {
        private readonly WaitingLayer _layer;
        private readonly DrawingCost _cost;
        private readonly double[] _light; // per batch, the cost of its largest feature, or 0 if that is a lot
        private readonly INativeBlock? _piece;
        private readonly int[] _heap; // indexes of runs
        private readonly int[] _next; // per run, position of its first item that is still to come
        private int _size;
        private (int Run, int First, int Count) _current; // Run is -1: in _piece

        public Walk(WaitingLayer layer, IMemoryLease memory, DrawingCost cost)
        {
            _layer = layer;
            _cost = cost;
            _light = new double[layer._batches.Count];
            for (var batch = 0; batch < _light.Length; batch++)
            {
                var largest = cost.Largest(layer._batches[batch]);
                _light[batch] = largest * PieceLength < DrawingCost.OfPiece ? largest : 0;
            }
            _next = new int[layer._runs.Count];
            _heap = new int[layer._runs.Count];
            for (var run = 0; run < _next.Length; run++)
            {
                if (layer._runs[run].Count > 0)
                {
                    _heap[_size++] = run;
                }
            }
            for (var i = _size / 2 - 1; i >= 0; i--)
            {
                Sink(i);
            }
            _piece = _size > 1 ? memory.Rent(PieceLength * Marshal.SizeOf<DrawItem>()) : null;
        }

        /// <summary>
        /// At most 1,024 items, and fewer if they are a lot of work, so that others get a turn in between. Valid until
        /// the next call of <see cref="MoveNext"/>.
        /// </summary>
        public ReadOnlySpan<DrawItem> Current =>
            (
                _current.Run < 0 ? MemoryMarshal.Cast<byte, DrawItem>(_piece!.Span) : Items(_layer._runs[_current.Run])
            ).Slice(_current.First, _current.Count);

        /// <summary>Whether a feature in the current piece is worth a closer look.</summary>
        public bool HasLarge { get; private set; }

        /// <summary>False: the end.</summary>
        public bool MoveNext()
        {
            HasLarge = false;
            if (_size == 0)
            {
                return false;
            }
            if (_piece is null)
            {
                Single();
                return true;
            }
            var piece = MemoryMarshal.Cast<byte, DrawItem>(_piece.Span);
            var count = 0;
            var cost = 0.0;
            while (count < PieceLength && cost < DrawingCost.OfPiece && _size > 0)
            {
                var run = _heap[0];
                var items = Items(_layer._runs[run]);
                cost += CostOf(items[_next[run]]);
                piece[count++] = items[_next[run]++];
                if (_next[run] == items.Length)
                {
                    _heap[0] = _heap[--_size];
                }
                Sink(0);
            }
            _current = (-1, 0, count);
            return true;
        }

        public void Dispose() => _piece?.Dispose();

        private void Single()
        {
            var run = _heap[0];
            var rest = Items(_layer._runs[run])[_next[run]..];
            var count = 0;
            for (var cost = 0.0; count < Math.Min(PieceLength, rest.Length) && cost < DrawingCost.OfPiece; count++)
            {
                cost += CostOf(rest[count]);
            }
            _current = (run, _next[run], count);
            _next[run] += count;
            if (count == rest.Length)
            {
                _size = 0;
            }
        }

        /// <summary>In most batches no feature is worth a closer look, which would cost more than sorting it.</summary>
        private double CostOf(in DrawItem item)
        {
            if (_light[item.Batch] is > 0 and var largest)
            {
                return largest;
            }
            HasLarge = true;
            return _cost.Of(_layer._batches[item.Batch], item.Feature, item.Feature + 1);
        }

        private void Sink(int i)
        {
            while (true)
            {
                var child = 2 * i + 1;
                if (child >= _size)
                {
                    return;
                }
                if (child + 1 < _size && Compare(_heap[child + 1], _heap[child]) < 0)
                {
                    child++;
                }
                if (Compare(_heap[i], _heap[child]) <= 0)
                {
                    return;
                }
                (_heap[i], _heap[child]) = (_heap[child], _heap[i]);
                i = child;
            }
        }

        private int Compare(int a, int b) =>
            _layer._order.Compare(Items(_layer._runs[a])[_next[a]], Items(_layer._runs[b])[_next[b]]);
    }

    /// <summary>
    /// Rule descending, so that the first rule ends on top, then key. Rows with the same rule and the same key are
    /// compared by their shape: the order of the rows in the table must never decide what lies on top. What is
    /// still equal looks the same.
    /// </summary>
    private sealed class ItemOrder(List<PixelBatch> batches) : IComparer<DrawItem>
    {
        public int Compare(DrawItem a, DrawItem b)
        {
            if (a.Rule != b.Rule)
            {
                return a.Rule > b.Rule ? -1 : 1;
            }
            var byKey = a.Key.CompareTo(b.Key);
            return byKey != 0 || a == b ? byKey : CompareShapes(a, b);
        }

        private int CompareShapes(DrawItem a, DrawItem b)
        {
            var (x, y) = (batches[a.Batch], batches[b.Batch]);
            var order = x.Kinds[a.Feature].CompareTo(y.Kinds[b.Feature]);
            if (order != 0)
            {
                return order;
            }
            if (x.Measures.Length > 0 && y.Measures.Length > 0)
            {
                var (m, n) = (x.Measures[a.Feature], y.Measures[b.Feature]);
                order = (m.MinX, m.MinY, m.MaxX, m.MaxY, m.Area, m.Length).CompareTo(
                    (n.MinX, n.MinY, n.MaxX, n.MaxY, n.Area, n.Length)
                );
                if (order != 0)
                {
                    return order;
                }
            }
            var p = new Outline(x, a.Feature);
            var q = new Outline(y, b.Feature);
            order = p.CompareSizes(q);
            return order != 0 ? order : p.Points.SequenceCompareTo(q.Points);
        }

        private readonly ref struct Outline
        {
            private readonly ReadOnlySpan<int> _parts;
            private readonly ReadOnlySpan<int> _rings;

            public Outline(PixelBatch batch, int feature)
            {
                var (firstPart, lastPart) = (batch.FirstPart[feature], batch.FirstPart[feature + 1]);
                _parts = batch.FirstRing[firstPart..(lastPart + 1)];
                _rings = batch.FirstVertex[_parts[0]..(_parts[^1] + 1)];
                Points = batch.Xy[(2 * _rings[0])..(2 * _rings[^1])];
            }

            public ReadOnlySpan<float> Points { get; }

            public int CompareSizes(Outline other)
            {
                var order = CompareSizes(_parts, other._parts);
                return order != 0 ? order : CompareSizes(_rings, other._rings);
            }

            private static int CompareSizes(ReadOnlySpan<int> a, ReadOnlySpan<int> b)
            {
                if (a.Length != b.Length)
                {
                    return a.Length.CompareTo(b.Length);
                }
                for (var i = 1; i < a.Length; i++)
                {
                    var order = (a[i] - a[0]).CompareTo(b[i] - b[0]);
                    if (order != 0)
                    {
                        return order;
                    }
                }
                return 0;
            }
        }
    }
}
