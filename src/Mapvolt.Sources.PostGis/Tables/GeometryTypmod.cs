namespace Mapvolt.Sources.PostGis.Tables;

/// <summary>
/// Reads the type modifier of a PostGIS geometry column, as <c>postgis_typmod_type</c>, <c>postgis_typmod_srid</c> and
/// <c>postgis_typmod_dims</c> do, so that the inspection calls no function of PostGIS for it. Total over every
/// <see cref="int"/>: it never throws.
/// </summary>
internal static class GeometryTypmod
{
    /// <summary>The declared SRID, 0 for none.</summary>
    public static int Srid(int typmod) => throw new NotImplementedException();

    /// <summary>The declared type as PostGIS writes it, for example <c>LineStringZ</c>, or <c>Geometry</c>.</summary>
    public static string Type(int typmod) => throw new NotImplementedException();

    /// <summary>The number of dimensions, or null when the column declares none.</summary>
    public static int? Dims(int typmod) => throw new NotImplementedException();
}
