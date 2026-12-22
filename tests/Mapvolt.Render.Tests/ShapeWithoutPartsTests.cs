using Mapvolt.Core;
using static Mapvolt.Render.Tests.Styles;

namespace Mapvolt.Render.Tests;

/// <summary>
/// The projection leaves a shape beyond the picture its kind, but no parts and a box that touches nothing: minimum
/// +infinity, maximum -infinity. The renderer draws nothing for it, and its neighbours stay as they are.
/// </summary>
public sealed class ShapeWithoutPartsTests
{
    private const float None = float.PositiveInfinity;

    public static TheoryData<string, CompiledRule, float> Styles =>
        new()
        {
            { "fill", Rule(Brown), 1 },
            { "fill and outline", Rule(Brown, Line(Dark, 3)), 1 },
            { "wide line and casing", Rule(Brown, Line(Red, 40, Dark, 20)), 1 },
            { "dashes", Rule(Brown, Line(Red, 4, null, 0, 6, 3)), 1 },
            { "half opaque", Rule(new Rgba(0, 0, 0, 128), Line(Dark, 2)), 0.5f },
        };

    [Theory]
    [MemberData(nameof(Styles))]
    public void A_polygon_and_a_line_without_parts_leave_the_picture_unchanged(
        string name,
        CompiledRule rule,
        float opacity
    )
    {
        Assert.NotEmpty(name);
        var style = Of(rule) with { Opacity = opacity };
        foreach (var overlap in new[] { true, false })
        {
            var alone = Draw(style, overlap, withoutParts: false);

            Assert.Equal(alone, Draw(style, overlap, withoutParts: true));
            Assert.Contains(alone, value => value != 255); // the neighbours are drawn
        }
    }

    private static byte[] Draw(CompiledStyle style, bool overlap, bool withoutParts)
    {
        // More than one cell of the renderer, and the upper left corner stays free: a box of zeros would lie there.
        var picture = FakePicture.White(600, 300);
        using var batch = new Batch(withoutParts);
        DrawItem[] items = [.. Enumerable.Range(0, batch.Kinds.Length).Select(i => new DrawItem((UInt128)i, 0, 0, i))];
        using var slot = new FakeSlot();
        using (var painter = new SkiaRasterizer().Begin(slot, picture, style, overlap, new FakeLease()))
        {
            painter.Draw(slot, [batch], items, DrawPass.Casing, default);
            painter.Draw(slot, [batch], items, DrawPass.Main, default);
        }

        return picture.Pixels.ToArray();
    }

    /// <summary>A square and a line. With shapes without parts at the start, between them and at the end.</summary>
    private sealed class Batch(bool withoutParts) : PixelBatch
    {
        private const GeometryKind Area = GeometryKind.Polygon;
        private const GeometryKind Path = GeometryKind.Line;

        private static readonly ShapeMeasure _nothing = new(None, None, -None, -None, 0, 0);
        private static readonly ShapeMeasure _square = new(100, 100, 200, 200, 10_000, 400);
        private static readonly ShapeMeasure _line = new(150, 250, 550, 250, 0, 400);

        public override ReadOnlySpan<GeometryKind> Kinds =>
            withoutParts ? [Area, Path, Area, Path, Area, Path, Path, Area] : [Area, Path];

        public override ReadOnlySpan<int> FirstPart => withoutParts ? [0, 0, 0, 1, 1, 1, 2, 2, 2] : [0, 1, 2];
        public override ReadOnlySpan<int> FirstRing => [0, 1, 2];
        public override ReadOnlySpan<int> FirstVertex => [0, 5, 7];
        public override ReadOnlySpan<float> Xy =>
            [100, 100, 200, 100, 200, 200, 100, 200, 100, 100, 150, 250, 550, 250];

        public override ReadOnlySpan<ShapeMeasure> Measures =>
            withoutParts
                ? new[] { _nothing, _nothing, _square, _nothing, _nothing, _line, _nothing, _nothing }
                : new[] { _square, _line };

        public override void Dispose() { }
    }
}
