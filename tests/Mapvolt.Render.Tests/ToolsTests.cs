using System.Reflection;
using System.Runtime.CompilerServices;
using Mapvolt.Core;
using static Mapvolt.Render.Tests.Styles;

namespace Mapvolt.Render.Tests;

/// <summary>
/// The tools stay with a CPU slot as long as the server runs, and no budget sees them. One huge shape must not leave
/// its size behind in every slot.
/// </summary>
public sealed class ToolsTests
{
    private const int Points = 1_000_000;

    public static TheoryData<string> Outlines => ["none", "solid", "dashed"];

    [Theory]
    [MemberData(nameof(Outlines))]
    public void After_a_polygon_of_a_million_points_the_tools_hold_at_most_64_KB(string outline)
    {
        using var slot = new FakeSlot();
        Stroke? line = outline switch
        {
            "solid" => Line(Dark, 1),
            "dashed" => Line(Dark, 1, null, 0, 4_000, 10), // the points of a whole dash are collected
            _ => null,
        };
        // Cells that lie wholly in the picture. One at the edge takes a fixed 256 KB, see CellWindow.
        var picture = FakePicture.White(512, 512);

        new Shapes().Polygon(0, Circle()).Draw(picture, Of(Rule(Red, line)), slot: slot);

        Assert.Equal(Red, picture[300, 300]); // in a cell whose points were moved
        Assert.InRange(ArraysOf(slot.State<PainterTools>(() => throw new InvalidOperationException())), 1, 64 << 10);
    }

    private static float[] Circle()
    {
        var xy = new float[2 * Points + 2];
        for (var i = 0; i < Points; i++)
        {
            var (sin, cos) = Math.SinCos(Math.Tau * i / Points);
            (xy[2 * i], xy[2 * i + 1]) = ((float)(256 + 200 * cos), (float)(256 + 200 * sin));
        }
        (xy[^2], xy[^1]) = (xy[0], xy[1]);
        return xy;
    }

    /// <summary>Bytes of all arrays that the tools and their parts hold.</summary>
    private static long ArraysOf(object owner)
    {
        var sum = 0L;
        for (var type = owner.GetType(); type is not null; type = type.BaseType)
        {
            foreach (
                var field in type.GetFields(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly
                )
            )
            {
                var value = field.GetValue(owner);
                if (value is Array { Length: var length } array)
                {
                    sum += (long)length * SizeOf(array.GetType().GetElementType()!);
                }
                else if (value is not null && value.GetType() is { IsClass: true, Namespace: "Mapvolt.Render" })
                {
                    sum += ArraysOf(value);
                }
            }
        }
        return sum;
    }

    private static int SizeOf(Type element) =>
        (int)
            typeof(Unsafe)
                .GetMethod(nameof(Unsafe.SizeOf), BindingFlags.Public | BindingFlags.Static)!
                .MakeGenericMethod(element)
                .Invoke(null, null)!;
}
