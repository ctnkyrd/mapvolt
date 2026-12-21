namespace Mapvolt.Sources.PostGis.Tables;

/// <summary>
/// Reads the type modifier of a PostGIS geometry column, as <c>postgis_typmod_type</c>, <c>postgis_typmod_srid</c> and
/// <c>postgis_typmod_dims</c> do, so that the inspection calls no function of PostGIS for it. Total over every
/// <see cref="int"/>: it never throws. A negative modifier means that the column declares nothing. Otherwise bit 0 is
/// M, bit 1 is Z, bits 2 to 7 the kind, bits 8 to 27 the SRID and bit 28 its sign.
/// </summary>
internal static class GeometryTypmod
{
    /// <summary>The kind of the bits 2 to 7 that PostGIS 3 does not write.</summary>
    public const string InvalidKind = "Invalid type";

    /// <summary>The declared SRID, 0 for none.</summary>
    public static int Srid(int typmod) => typmod < 0 ? 0 : ((typmod & 0x0FFFFF00) - (typmod & 0x10000000)) >> 8;

    /// <summary>The declared type as PostGIS writes it, for example <c>LineStringZ</c>, or <c>Geometry</c>.</summary>
    public static string Type(int typmod) =>
        typmod < 0 ? "Geometry" : Kind(typmod) + ((typmod & 2) != 0 ? "Z" : "") + ((typmod & 1) != 0 ? "M" : "");

    /// <summary>The number of dimensions, or null when the column declares none.</summary>
    public static int? Dims(int typmod) => typmod < 0 ? null : 2 + ((typmod >> 1) & 1) + (typmod & 1);

    /// <summary>The declared kind without Z and M, for example <c>LineString</c>.</summary>
    public static string Kind(int typmod) =>
        typmod < 0
            ? "Geometry"
            : ((typmod & 0xFC) >> 2) switch
            {
                0 => "Geometry",
                1 => "Point",
                2 => "LineString",
                3 => "Polygon",
                4 => "MultiPoint",
                5 => "MultiLineString",
                6 => "MultiPolygon",
                7 => "GeometryCollection",
                8 => "CircularString",
                9 => "CompoundCurve",
                10 => "CurvePolygon",
                11 => "MultiCurve",
                12 => "MultiSurface",
                13 => "PolyhedralSurface",
                14 => "Triangle",
                15 => "Tin",
                16 => "NurbsCurve",
                _ => InvalidKind,
            };
}
