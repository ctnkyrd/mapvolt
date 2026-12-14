using System.Diagnostics;
using Mapvolt.Core;
using static Mapvolt.Render.Tests.Styles;

namespace Mapvolt.Render.Tests;

/// <summary>Draw ends soon after the cancel, also within a single large feature, and leaves a usable slot.</summary>
public sealed class CancelTests
{
    /// <summary>One cell. With more of them the check between two cells would hide that one within a cell is missing.</summary>
    private const int Side = 256;

    [Theory]
    [InlineData("line with a casing")]
    [InlineData("dashed line")]
    [InlineData("large symbols")]
    [InlineData("points of one feature")]
    public void Drawing_ends_soon_after_the_cancel(string what)
    {
        var random = new Random(4);
        var shapes = new Shapes();
        var line = Line(Red, 5, Dark, 1);
        CompiledStyle style;
        switch (what)
        {
            case "large symbols":
                for (var i = 0; i < 1024; i++)
                {
                    shapes.Point(0, random.Next(Side), random.Next(Side));
                }
                style = Of(Rule(symbol: new Symbol(SymbolShape.Circle, 1000, Red, Line(Dark, 2, null, 0, 0.5f, 0.5f))));
                break;
            case "points of one feature":
                shapes.Point(0, [.. Enumerable.Range(0, 400_000).Select(_ => random.NextSingle() * Side)]);
                style = Of(Rule(symbol: new Symbol(SymbolShape.Circle, 30, Red, line)));
                break;
            default:
                var xy = new float[2_000_000];
                (xy[0], xy[1]) = (Side / 2, Side / 2);
                for (var i = 2; i < xy.Length; i++)
                {
                    xy[i] = Math.Clamp(xy[i - 2] + random.NextSingle() * 8 - 4, 0, Side);
                }
                shapes.Line(0, xy);
                style = Of(Rule(line: what == "dashed line" ? Line(Red, 5, null, 0, 1, 1) : line));
                break;
        }
        var (batch, items) = shapes.Build();
        using var slot = new FakeSlot();
        using var stop = new CancellationTokenSource();
        using (
            var painter = new SkiaRasterizer().Begin(slot, FakePicture.White(Side, Side), style, true, new FakeLease())
        )
        {
            // A thread of its own: a timer needs the thread pool, and other tests can keep that busy for a second.
            var cancelled = 0L;
            var canceller = new Thread(() =>
            {
                Thread.Sleep(30);
                cancelled = Stopwatch.GetTimestamp();
                stop.Cancel();
            });
            canceller.Start();
            long ended;
            try
            {
                Assert.Throws<OperationCanceledException>(() =>
                    painter.Draw(slot, [batch], items, DrawPass.Main, stop.Token)
                );
                ended = Stopwatch.GetTimestamp();
            }
            finally
            {
                canceller.Join(); // it uses the source, which must not be disposed before
            }

            // Some 20 ms in Release. Much more here, because the machine may be busy with other tests.
            Assert.InRange(Stopwatch.GetElapsedTime(cancelled, ended).TotalMilliseconds, 0, 1_000);
        }

        // What the cancelled call left in the slot must not show in the next map.
        var small = new Shapes().Line(0, 5, 5, 60, 40).Polygon(0, Shapes.Box(10, 10, 50, 50)).Point(0, 30, 30);
        var next = Of(Rule(Brown, Line(Dark, 2, null, 0, 4, 3), new Symbol(SymbolShape.Cross, 12, Red, null)));
        var (used, fresh) = (FakePicture.White(64, 64, 200, 230), FakePicture.White(64, 64, 200, 230));
        small.Draw(used, next, slot: slot);
        small.Draw(fresh, next);
        Assert.Equal(fresh.Pixels, used.Pixels);
    }
}
