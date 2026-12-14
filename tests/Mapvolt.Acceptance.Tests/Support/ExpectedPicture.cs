namespace Mapvolt.Acceptance.Tests.Support;

/// <summary>
/// The picture a test expects, painted with rectangles of whole pixels. The shapes of the seed lie on pixel edges, so
/// this arithmetic is exact and needs no drawing library. Columns count from the left, rows from the top; the right
/// and the bottom edge are not included.
/// </summary>
public sealed class ExpectedPicture
{
    /// <summary>What rounding of colours and of coordinates (0.05 px at most, 0 for whole units) may change.</summary>
    public const int Tolerance = 3;

    private readonly Pixel[] _pixels;
    private readonly bool[] _ignored;

    public ExpectedPicture(string background = "#ffffff", int width = 256, int height = 256)
    {
        (Width, Height) = (width, height);
        _pixels = new Pixel[width * height];
        _ignored = new bool[width * height];
        Array.Fill(_pixels, Pixel.Of(background));
    }

    public int Width { get; }
    public int Height { get; }

    /// <summary>Paints an opaque rectangle.</summary>
    public ExpectedPicture Fill(int left, int top, int right, int bottom, string colour) =>
        Change(left, top, right, bottom, _ => Pixel.Of(colour));

    /// <summary>Lays a colour over an opaque picture: alpha x colour + (1 - alpha) x below.</summary>
    public ExpectedPicture Blend(int left, int top, int right, int bottom, string colour, double alpha)
    {
        var above = Pixel.Of(colour);
        return Change(left, top, right, bottom, below => new Pixel(
            Mix(above.R, below.R, alpha),
            Mix(above.G, below.G, alpha),
            Mix(above.B, below.B, alpha),
            255
        ));
    }

    /// <summary>Leaves out pixels that the specification does not fix, such as corners of outlines.</summary>
    public ExpectedPicture Ignore(int left, int top, int right, int bottom)
    {
        ForEach(left, top, right, bottom, i => _ignored[i] = true);
        return this;
    }

    /// <summary>Leaves out the pixels on both sides of the edges of a rectangle, where covers of less than one are right.</summary>
    public ExpectedPicture IgnoreEdges(int left, int top, int right, int bottom) =>
        Ignore(left - 1, top - 1, right + 1, top + 1)
            .Ignore(left - 1, bottom - 1, right + 1, bottom + 1)
            .Ignore(left - 1, top - 1, left + 1, bottom + 1)
            .Ignore(right - 1, top - 1, right + 1, bottom + 1);

    public void AssertEqualTo(Png actual)
    {
        Assert.Equal((Width, Height), (actual.Width, actual.Height));
        var wrong = 0;
        var first = "";
        for (var row = 0; row < Height; row++)
        {
            for (var column = 0; column < Width; column++)
            {
                var i = row * Width + column;
                if (_ignored[i] || _pixels[i].DistanceTo(actual[column, row]) <= Tolerance)
                {
                    continue;
                }
                if (wrong++ == 0)
                {
                    first =
                        $"the first in column {column}, row {row}: expected {_pixels[i]}, got {actual[column, row]}";
                }
            }
        }
        Assert.True(wrong == 0, $"{wrong} pixels differ, {first}.");
    }

    private static byte Mix(byte above, byte below, double alpha) =>
        (byte)Math.Round(alpha * above + (1 - alpha) * below, MidpointRounding.AwayFromZero);

    private ExpectedPicture Change(int left, int top, int right, int bottom, Func<Pixel, Pixel> change)
    {
        ForEach(left, top, right, bottom, i => _pixels[i] = change(_pixels[i]));
        return this;
    }

    private void ForEach(int left, int top, int right, int bottom, Action<int> action)
    {
        for (var row = Math.Max(top, 0); row < Math.Min(bottom, Height); row++)
        {
            for (var column = Math.Max(left, 0); column < Math.Min(right, Width); column++)
            {
                action(row * Width + column);
            }
        }
    }
}
