using System.Collections.Immutable;
using System.IO.Hashing;
using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Config;

/// <summary>The style of a layer without <c>styles</c> (section 2.1).</summary>
internal static class DefaultStyle
{
    // 12 colours of middle strength; the fill is the same colour mixed with white.
    private static readonly Rgba[] Palette =
    [
        new(0x3b, 0x6f, 0xb6, 255),
        new(0xd9, 0x82, 0x2b, 255),
        new(0x3f, 0x9b, 0x5a, 255),
        new(0xc4, 0x45, 0x3c, 255),
        new(0x7d, 0x5b, 0xa6, 255),
        new(0x8a, 0x6b, 0x4f, 255),
        new(0xd0, 0x6a, 0x9c, 255),
        new(0x6b, 0x7a, 0x8f, 255),
        new(0xa8, 0xa6, 0x2f, 255),
        new(0x2a, 0xa3, 0xa8, 255),
        new(0xb8, 0x86, 0x3b, 255),
        new(0x4f, 0x5d, 0x9c, 255),
    ];

    /// <summary>
    /// The colours handed out so far in one document. The colour of a layer starts at a hash of its name, which
    /// is the same after every restart. If an earlier layer has it, the next free one of the list is taken. When all
    /// 12 are taken, the colours repeat from the start. Layers must be given in the order of the document.
    /// </summary>
    internal sealed class Colours
    {
        private readonly Rgba[] _taken = new Rgba[Palette.Length];
        private int _count;

        public Rgba Next(string layerName)
        {
            if (_count == Palette.Length)
            {
                _count = 0;
            }

            var colour = Choose(layerName, _taken.AsSpan(0, _count));
            _taken[_count++] = colour;
            return colour;
        }
    }

    /// <summary>The first colour that is not in <paramref name="taken"/>, from the hash of the name on.</summary>
    public static Rgba Choose(string layerName, ReadOnlySpan<Rgba> taken)
    {
        var at = (int)(XxHash32.HashToUInt32(Encoding.UTF8.GetBytes(layerName)) % (uint)Palette.Length);
        while (taken.Contains(Palette[at]))
        {
            at = (at + 1) % Palette.Length;
        }

        return Palette[at];
    }

    /// <summary>
    /// One rule that fits the kind of the layer: polygons with a light fill and a 1 px outline, lines of 1.5 px,
    /// points as circles of 6 px. When the layer holds several kinds, or the kind is not known, the rule has all three.
    /// </summary>
    public static CompiledStyle Create(Rgba colour, GeometryKind? kind)
    {
        Rgba? fill = null;
        Stroke? line = null;
        Symbol? symbol = null;
        if (kind is null or GeometryKind.Empty or GeometryKind.Polygon)
        {
            fill = Light(colour);
        }

        if (kind is null or GeometryKind.Empty or GeometryKind.Line)
        {
            line = new Stroke(colour, 1.5f, [], null, 0);
        }
        else if (kind is GeometryKind.Polygon)
        {
            line = new Stroke(colour, 1f, [], null, 0);
        }

        if (kind is null or GeometryKind.Empty or GeometryKind.Point)
        {
            symbol = new Symbol(SymbolShape.Circle, 6f, colour, null);
        }

        return new CompiledStyle("default", 1f, [new CompiledRule(-1, 0, double.PositiveInfinity, fill, line, symbol)]);
    }

    // Opaque, so that the fills of neighbours close their seams (section 2.1).
    private static Rgba Light(Rgba c) => new(Mix(c.R), Mix(c.G), Mix(c.B), 255);

    private static byte Mix(byte channel) => (byte)((channel * 35 + 255 * 65) / 100);
}
