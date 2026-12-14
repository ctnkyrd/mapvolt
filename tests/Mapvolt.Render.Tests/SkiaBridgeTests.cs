using Mapvolt.Core;
using SkiaSharp;

namespace Mapvolt.Render.Tests;

public sealed class SkiaBridgeTests
{
    private static readonly PixelSize _size = new(64, 64);
    private static readonly Cell _whole = new(0, 0, 64, 64);

    /// <summary>The names and parameters of the native functions are not part of what SkiaSharp promises.</summary>
    [Fact]
    public void SkiaSharp_is_the_version_that_was_checked()
    {
        const string Managed = "4.159.0.0";
        const string Native = "159.0";
        var managed = typeof(SKCanvas).Assembly.GetName().Version?.ToString();
        var native = SkiaSharpVersion.Native.ToString();

        Assert.True(
            managed == Managed && native == Native,
            $"""
            SkiaBridge.cs was checked with SkiaSharp {Managed} (native {Native}). Loaded are {managed} and {native}.
            Before you change the versions in this test:
            1. Compare every function that SkiaPath imports with the new sk_pathbuilder.h, sk_path.h and sk_canvas.h
               of SkiaSharp's C API: name, order and types of the parameters, result, and who frees the path.
               A wrong parameter does not fail, it damages memory.
            2. Check that detaching a path still leaves its builder empty. SkiaPath.Clear relies on it.
            3. Check that the names exist in the native library of every platform we ship, Linux x64 and arm64 too.
            4. Run all tests of this project on Linux as well.
            5. Measure whether SKPath still allocates for each path. If not, remove the direct calls.
            """
        );
    }

    /// <summary>The same points through the public classes of SkiaSharp, point by point.</summary>
    [Theory]
    [InlineData("polygon with a hole")]
    [InlineData("open line")]
    [InlineData("closed line")]
    [InlineData("closed line, first point repeated at the end")]
    [InlineData("repeated point")]
    [InlineData("nothing but one point")]
    public void A_path_gives_the_same_pixels_as_SKPath(string shape)
    {
        (float[] Xy, bool Closed)[] pieces = shape switch
        {
            "polygon with a hole" =>
            [
                ([5.3f, 6, 58, 8.6f, 55, 57, 7, 52.2f], true),
                ([20, 20.4f, 22, 42, 41.7f, 40, 40, 21], true), // the other way round
            ],
            "open line" => [([6, 50, 20.5f, 10, 35, 48.3f, 57, 12], false)],
            "closed line" => [([8, 9.5f, 54.4f, 14, 30, 55], true)],
            "closed line, first point repeated at the end" => [([8, 9.5f, 54.4f, 14, 30, 55, 8, 9.5f], true)],
            "repeated point" => [([6, 50, 20.5f, 10, 20.5f, 10, 20.5f, 10, 57, 30], false)],
            _ => [([30, 30, 30, 30], false)],
        };
        using var path = new SkiaPath();
        using var builder = new SKPathBuilder();
        // Something drawn before must leave nothing behind.
        path.Add([0, 0, 64, 0, 64, 64], closed: true);
        Draw(new byte[64 * 64 * 4], (canvas, paint) => path.Draw(canvas, paint));
        path.Clear();
        foreach (var (xy, closed) in pieces)
        {
            path.Add(xy, closed);
            builder.MoveTo(xy[0], xy[1]);
            for (var i = 2; i < xy.Length; i += 2)
            {
                builder.LineTo(xy[i], xy[i + 1]);
            }
            if (closed)
            {
                builder.Close();
            }
        }
        using var expectedPath = builder.Detach();
        var actual = new byte[64 * 64 * 4];
        var expected = new byte[64 * 64 * 4];

        Draw(actual, (canvas, paint) => path.Draw(canvas, paint));
        Draw(expected, (canvas, paint) => canvas.DrawPath(expectedPath, paint));

        Assert.NotEqual(-1, expected.AsSpan().IndexOfAnyExcept((byte)0));
        Assert.Equal(expected, actual);

        static void Draw(byte[] pixels, Action<SKCanvas, SKPaint> draw)
        {
            using var fill = new SKPaint { IsAntialias = true, Color = new SKColor(200, 90, 40, 150) };
            using var mitre = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.5f,
                Color = new SKColor(20, 60, 180),
            };
            using var round = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 5,
                StrokeCap = SKStrokeCap.Round,
                StrokeJoin = SKStrokeJoin.Round,
                Color = new SKColor(30, 140, 60, 120),
            };
            SkiaBridge.Paint(pixels, _size, _whole, 0, (canvas, _) =>
            {
                draw(canvas, fill);
                draw(canvas, mitre);
                draw(canvas, round);
            });
        }
    }

    [Fact]
    public void Wrong_sizes_never_reach_Skia()
    {
        var pixels = new byte[64 * 64 * 4];
        Assert.Throws<ArgumentException>(() => Paint(new byte[10], _size));
        Assert.Throws<ArgumentException>(() => Paint(pixels, new PixelSize(64, 65)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Paint(pixels, new PixelSize(0, 64)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Paint(pixels, new PixelSize(70_000, 70_000)));

        static void Paint(byte[] data, PixelSize size) => SkiaBridge.Paint(data, size, _whole, 0, static (_, _) => { });
    }

    [Theory]
    [InlineData(-1, 0, 10, 10)]
    [InlineData(0, -1, 10, 10)]
    [InlineData(0, 0, 0, 10)]
    [InlineData(0, 0, 65, 10)]
    [InlineData(60, 0, 5, 10)]
    [InlineData(0, 60, 10, 5)]
    [InlineData(60, 60, int.MaxValue, int.MaxValue)]
    public void A_region_outside_the_picture_is_refused(int x, int y, int width, int height)
    {
        var region = new Cell(x, y, width, height);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SkiaBridge.Paint(new byte[64 * 64 * 4], _size, region, 0, static (_, _) => { })
        );
    }

    [Fact]
    public void Drawing_stays_inside_its_region()
    {
        var pixels = new byte[64 * 64 * 4];
        var region = new Cell(40, 30, 24, 34); // touches the right and the lower edge
        SkiaBridge.Paint(pixels, _size, region, 0, static (canvas, _) => canvas.Clear(SKColors.White));

        for (var i = 0; i < 64 * 64; i++)
        {
            Assert.Equal(i % 64 >= 40 && i / 64 >= 30 ? 255 : 0, pixels[4 * i]);
        }
    }

    [Fact]
    public void A_canvas_kept_too_long_is_refused()
    {
        SKCanvas? kept = null;
        using var paint = new SKPaint();
        using var path = new SkiaPath();
        path.Add([1, 1, 5, 1, 5, 5], closed: true);
        SkiaBridge.Paint(new byte[64 * 64 * 4], _size, _whole, 0, (canvas, _) => kept = canvas);

        Assert.Throws<ObjectDisposedException>(() => path.Draw(kept!, paint));
    }

    [Fact]
    public void A_path_checks_its_use()
    {
        using var paint = new SKPaint();
        var path = new SkiaPath();
        path.Clear();
        path.Clear();
        Assert.Throws<ArgumentException>(() => path.Add(new float[3], closed: false));
        path.Add([], closed: true);
        SkiaBridge.Paint(new byte[64 * 64 * 4], _size, _whole, 0, (canvas, _) =>
        {
            path.Draw(canvas, paint);
            path.Draw(canvas, paint);
        });
        Assert.Throws<InvalidOperationException>(() => path.Add(new float[4], closed: false));
        path.Dispose();
        path.Dispose();
        Assert.Throws<ObjectDisposedException>(path.Clear);
        Assert.Throws<ObjectDisposedException>(() => path.Add(new float[4], closed: false));
    }

    [Fact]
    public void Wild_numbers_never_write_outside_the_picture()
    {
        const int Guard = 64;
        var random = new Random(7);
        var memory = new byte[Guard + 64 * 64 * 4 + Guard];
        memory.AsSpan().Fill(0xAB);
        using var path = new SkiaPath();
        using var fill = new SKPaint { IsAntialias = true };
        using var line = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 3,
        };
        for (var round = 0; round < 10_000; round++)
        {
            var xy = new float[2 * random.Next(0, 40)];
            for (var i = 0; i < xy.Length; i++)
            {
                xy[i] = random.Next(round % 3 == 0 ? 12 : 60) switch
                {
                    0 => float.NaN,
                    1 => float.PositiveInfinity,
                    2 => 1e30f,
                    3 => -1e9f,
                    4 => random.NextSingle() * 40_000,
                    _ => random.NextSingle() * 100 - 20,
                };
            }
            path.Clear();
            path.Add(xy, closed: round % 2 == 0);
            SkiaBridge.Paint(memory.AsSpan(Guard, 64 * 64 * 4), _size, _whole, 0, (canvas, _) =>
            {
                path.Draw(canvas, fill);
                path.Draw(canvas, line);
            });
        }
        Assert.Equal(-1, memory.AsSpan(0, Guard).IndexOfAnyExcept((byte)0xAB));
        Assert.Equal(-1, memory.AsSpan(memory.Length - Guard).IndexOfAnyExcept((byte)0xAB));
    }
}
