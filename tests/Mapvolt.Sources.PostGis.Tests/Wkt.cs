using System.Globalization;
using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Reads the text output of PostGIS. This is the independent side of the comparison: it shares no code with the decoders.
/// </summary>
internal static class Wkt
{
    /// <summary>The parts of each kind, in the order of the text. Z and M are dropped, empty members too.</summary>
    public static Dictionary<GeometryKind, List<double[][]>> Read(string text)
    {
        var found = new Dictionary<GeometryKind, List<double[][]>>();
        var position = 0;
        Geometry(text, ref position, found);
        Assert.Equal(text.Length, position);
        return found;
    }

    private static void Geometry(string text, ref int at, Dictionary<GeometryKind, List<double[][]>> found)
    {
        var start = at;
        while (at < text.Length && (char.IsLetter(text[at]) || text[at] == ' '))
        {
            at++;
        }

        var words = text[start..at].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words[^1] == "EMPTY")
        {
            return;
        }

        switch (words[0])
        {
            case "GEOMETRYCOLLECTION":
                at++;
                while (text[at - 1] != ')')
                {
                    Geometry(text, ref at, found);
                    at++;
                }

                break;
            case "POINT":
                Add(found, GeometryKind.Point, [Numbers(text, ref at)]);
                break;
            case "LINESTRING":
                Add(found, GeometryKind.Line, [Numbers(text, ref at)]);
                break;
            case "POLYGON":
                Add(found, GeometryKind.Polygon, Rings(text, ref at));
                break;
            case "MULTIPOINT":
                foreach (var point in Rings(text, ref at))
                {
                    Add(found, GeometryKind.Point, [point]);
                }

                break;
            case "MULTILINESTRING":
                foreach (var line in Rings(text, ref at))
                {
                    Add(found, GeometryKind.Line, [line]);
                }

                break;
            case "MULTIPOLYGON":
                at++;
                while (text[at - 1] != ')')
                {
                    var rings = Rings(text, ref at);
                    if (rings.Length > 0)
                    {
                        Add(found, GeometryKind.Polygon, rings);
                    }

                    at++;
                }

                break;
            default:
                throw new FormatException(words[0]);
        }
    }

    private static void Add(Dictionary<GeometryKind, List<double[][]>> found, GeometryKind kind, double[][] part)
    {
        if (!found.TryGetValue(kind, out var parts))
        {
            found[kind] = parts = [];
        }

        parts.Add(part);
    }

    /// <summary>( item , item ) where an item is a list of numbers or EMPTY.</summary>
    private static double[][] Rings(string text, ref int at)
    {
        if (Empty(text, ref at))
        {
            return [];
        }

        var rings = new List<double[]>();
        at++;
        while (text[at - 1] != ')')
        {
            if (!Empty(text, ref at))
            {
                rings.Add(Numbers(text, ref at));
            }

            at++;
        }

        return [.. rings];
    }

    private static bool Empty(string text, ref int at)
    {
        if (text[at] != 'E')
        {
            return false;
        }

        at += "EMPTY".Length;
        return true;
    }

    private static double[] Numbers(string text, ref int at)
    {
        var end = text.IndexOf(')', at);
        var xy = new List<double>();
        foreach (var vertex in text[(at + 1)..end].Split(','))
        {
            var numbers = vertex.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            xy.Add(double.Parse(numbers[0], CultureInfo.InvariantCulture));
            xy.Add(double.Parse(numbers[1], CultureInfo.InvariantCulture));
        }

        at = end + 1;
        return [.. xy];
    }
}
