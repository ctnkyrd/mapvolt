namespace Mapvolt.Render;

/// <summary>Arithmetic on pixels with premultiplied alpha, four channels of 8 bits in one number.</summary>
internal static class Blending
{
    private const uint Pairs = 0x00FF00FF;

    /// <summary>Puts <paramref name="layer"/> over <paramref name="target"/>. Opacity: 0 to 255.</summary>
    public static void Over(ReadOnlySpan<uint> layer, Span<uint> target, uint opacity)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(opacity, 255u);
        ArgumentOutOfRangeException.ThrowIfNotEqual(layer.Length, target.Length);
        for (var i = 0; i < layer.Length; i++)
        {
            var pixel = layer[i];
            if (pixel == 0)
            {
                continue; // most of a map is empty
            }
            pixel = Scale(pixel, opacity);
            target[i] = pixel + Scale(target[i], 255 - (pixel >> 24));
        }
    }

    /// <summary>All four channels times factor / 255, rounded to the nearest. Two channels at a time.</summary>
    public static uint Scale(uint pixel, uint factor)
    {
        var even = (pixel & Pairs) * factor + 0x00800080;
        var odd = ((pixel >> 8) & Pairs) * factor + 0x00800080;
        even = ((even + ((even >> 8) & Pairs)) >> 8) & Pairs;
        odd = (odd + ((odd >> 8) & Pairs)) & ~Pairs;
        return even | odd;
    }
}
