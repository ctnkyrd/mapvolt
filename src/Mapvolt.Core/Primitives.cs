namespace Mapvolt.Core;

/// <summary>An axis-aligned box in the units of its coordinate system, east first.</summary>
public readonly record struct Box(double MinX, double MinY, double MaxX, double MaxY);

/// <summary>Width and height of a picture in pixels.</summary>
public readonly record struct PixelSize(int Width, int Height);

/// <summary>A colour with 8 bits per channel.</summary>
public readonly record struct Rgba(byte R, byte G, byte B, byte A);
