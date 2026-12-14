using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Mapvolt.Core;

namespace Mapvolt.Render.Tests;

internal sealed class FakeSlot : ICpuSlot
{
    private readonly Dictionary<Type, IDisposable> _states = [];

    public T State<T>(Func<T> create)
        where T : class, IDisposable
    {
        if (!_states.TryGetValue(typeof(T), out var state))
        {
            _states[typeof(T)] = state = create();
        }
        return (T)state;
    }

    public void Dispose()
    {
        foreach (var state in _states.Values)
        {
            state.Dispose();
        }
    }
}

internal sealed class FakeLease : IMemoryLease
{
    public int Open { get; private set; }

    public bool TryGrow(long bytes) => true;

    public ValueTask GrowAsync(long bytes, CancellationToken ct) => ValueTask.CompletedTask;

    public INativeBlock Rent(int bytes)
    {
        Open++;
        return new Block(this, bytes);
    }

    public void BlocksMayStay() => throw new NotSupportedException();

    public void Dispose() { }

    private sealed class Block : INativeBlock
    {
        private readonly FakeLease _owner;
        private readonly byte[] _data;

        public Block(FakeLease owner, int bytes)
        {
            _owner = owner;
            _data = new byte[bytes];
            _data.AsSpan().Fill(0xCD); // as the real one in a debug build
        }

        public Span<byte> Span => _data;

        public void Dispose() => _owner.Open--;
    }
}

internal sealed class FakePicture : Picture
{
    private readonly byte[] _pixels;

    private FakePicture(int width, int height, Rgba background = default)
    {
        _pixels = new byte[width * height * 4];
        MemoryMarshal.Cast<byte, Rgba>(_pixels.AsSpan()).Fill(background);
    }

    public static FakePicture White(int width, int height, long gridX = 0, long gridY = 0) =>
        new(width, height, new Rgba(255, 255, 255, 255))
        {
            Size = new PixelSize(width, height),
            GridX = gridX,
            GridY = gridY,
        };

    public static FakePicture Empty(int width, int height) =>
        new(width, height)
        {
            Size = new PixelSize(width, height),
            GridX = 0,
            GridY = 0,
        };

    public override Span<byte> Pixels => _pixels;

    public Rgba this[int x, int y] => MemoryMarshal.Cast<byte, Rgba>(_pixels.AsSpan())[y * Size.Width + x];

    public override void Dispose() { }
}

/// <summary>Shapes in pixels. Draws them the way the Engine does: sorted, in pieces, casings first.</summary>
internal sealed class Shapes
{
    private readonly List<(GeometryKind Kind, int Rule, float[][] Rings)> _shapes = [];

    public Shapes Polygon(int rule, params float[][] rings) => Add(GeometryKind.Polygon, rule, rings);

    public Shapes Line(int rule, params float[] xy) => Add(GeometryKind.Line, rule, [xy]);

    public Shapes Point(int rule, params float[] xy) => Add(GeometryKind.Point, rule, [xy]);

    public static float[] Box(float x0, float y0, float x1, float y1) => [x0, y0, x1, y0, x1, y1, x0, y1, x0, y0];

    public void Round(float steps)
    {
        foreach (var ring in _shapes.SelectMany(shape => shape.Rings))
        {
            for (var i = 0; i < ring.Length; i++)
            {
                ring[i] = MathF.Round(ring[i] * steps) / steps;
            }
        }
    }

    private Shapes Add(GeometryKind kind, int rule, float[][] rings)
    {
        _shapes.Add((kind, rule, rings));
        return this;
    }

    public (PixelBatch Batch, DrawItem[] Items) Build(float dx = 0, float dy = 0)
    {
        var items = _shapes
            .Select((shape, i) => new DrawItem((UInt128)i, shape.Rule, 0, i))
            .OrderByDescending(item => item.Rule)
            .ThenBy(item => item.Key)
            .ToArray();
        return (new Batch(_shapes, dx, dy), items);
    }

    public void Draw(
        Picture picture,
        CompiledStyle style,
        float dx = 0,
        float dy = 0,
        bool overlap = true,
        FakeSlot? slot = null
    )
    {
        var (batch, items) = Build(dx, dy);
        using var own = new FakeSlot();
        var memory = new FakeLease();
        using (var painter = new SkiaRasterizer().Begin(slot ?? own, picture, style, overlap, memory))
        {
            foreach (var pass in (ReadOnlySpan<DrawPass>)[DrawPass.Casing, DrawPass.Main])
            {
                for (var i = 0; i < items.Length; i += 1024)
                {
                    painter.Draw(
                        slot ?? own,
                        [batch],
                        items.AsSpan(i, Math.Min(1024, items.Length - i)),
                        pass,
                        default
                    );
                }
            }
        }
        Assert.Equal(0, memory.Open);
    }

    private sealed class Batch : PixelBatch
    {
        private readonly GeometryKind[] _kinds;
        private readonly int[] _firstPart;
        private readonly int[] _firstRing;
        private readonly int[] _firstVertex;
        private readonly float[] _xy;
        private readonly ShapeMeasure[] _measures;

        public Batch(List<(GeometryKind Kind, int Rule, float[][] Rings)> shapes, float dx, float dy)
        {
            _kinds = [.. shapes.Select(s => s.Kind)];
            _measures = new ShapeMeasure[shapes.Count];
            List<int> part = [0];
            List<int> ring = [0];
            List<int> vertex = [0];
            List<float> xy = [];
            for (var i = 0; i < shapes.Count; i++)
            {
                var first = xy.Count;
                var area = 0f;
                foreach (var points in shapes[i].Rings)
                {
                    for (var p = 0; p < points.Length; p += 2)
                    {
                        xy.Add(points[p] - dx);
                        xy.Add(points[p + 1] - dy);
                        var q = (p + 2) % points.Length;
                        area += (points[p] * points[q + 1] - points[q] * points[p + 1]) / 2;
                    }
                    vertex.Add(xy.Count / 2);
                }
                ring.Add(vertex.Count - 1);
                part.Add(ring.Count - 1);
                var own = CollectionsMarshal.AsSpan(xy)[first..];
                var (x0, y0, x1, y1) = (float.MaxValue, float.MaxValue, float.MinValue, float.MinValue);
                for (var p = 0; p < own.Length; p += 2)
                {
                    (x0, x1) = (Math.Min(x0, own[p]), Math.Max(x1, own[p]));
                    (y0, y1) = (Math.Min(y0, own[p + 1]), Math.Max(y1, own[p + 1]));
                }
                _measures[i] = new ShapeMeasure(x0, y0, x1, y1, MathF.Abs(area), 0);
            }
            (_firstPart, _firstRing, _firstVertex, _xy) = ([.. part], [.. ring], [.. vertex], [.. xy]);
        }

        public override ReadOnlySpan<GeometryKind> Kinds => _kinds;
        public override ReadOnlySpan<int> FirstPart => _firstPart;
        public override ReadOnlySpan<int> FirstRing => _firstRing;
        public override ReadOnlySpan<int> FirstVertex => _firstVertex;
        public override ReadOnlySpan<float> Xy => _xy;
        public override ReadOnlySpan<ShapeMeasure> Measures => _measures;

        public override void Dispose() { }
    }
}

internal static class Styles
{
    public static readonly Rgba Brown = new(176, 128, 96, 255);
    public static readonly Rgba Dark = new(96, 64, 32, 255);
    public static readonly Rgba Red = new(208, 80, 64, 255);

    public static CompiledStyle Of(params CompiledRule[] rules) => new("default", 1, [.. rules]);

    public static CompiledRule Rule(Rgba? fill = null, Stroke? line = null, Symbol? symbol = null) =>
        new(-1, 0, double.PositiveInfinity, fill, line, symbol);

    public static Stroke Line(
        Rgba color,
        float width,
        Rgba? casing = null,
        float casingWidth = 0,
        params float[] dash
    ) => new(color, width, [.. dash], casing, casingWidth);

    public static int Difference(Rgba a, Rgba b) =>
        Math.Max(
            Math.Max(Math.Abs(a.R - b.R), Math.Abs(a.G - b.G)),
            Math.Max(Math.Abs(a.B - b.B), Math.Abs(a.A - b.A))
        );
}
