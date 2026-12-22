using System.Collections.Immutable;
using System.Globalization;
using Mapvolt.Core;

namespace Mapvolt.Host;

/// <summary>
/// What the conversion of a table lacks. The order is the order in the log, after all kinds of the inspection.
/// </summary>
internal enum OperationWarning
{
    Ballpark,
    MissingGrid,
    OutsideOperation,
    OutsideArea,
}

/// <summary>
/// The warnings about the conversion from the system of a table to longitude and latitude, from the data in the
/// snapshot. No text holds a coordinate: each ANALYZE moves an estimate, and an old warning would look new.
/// </summary>
internal static class OperationWarnings
{
    private const int LongestName = 100;
    private const int MostGrids = 3;

    public static IEnumerable<(OperationWarning Kind, string Text)> Of(CompiledLayer layer)
    {
        var crs = layer.Facts.Crs;
        // A system that the formulas serve has no operation, and its data may well reach beyond the world.
        if (crs.Operations.FirstOrDefault(o => o.To == "EPSG:4326") is not { } operation)
        {
            yield break;
        }

        if (operation.IsBallpark)
        {
            yield return (
                OperationWarning.Ballpark,
                $"Only a rough conversion from {crs.Id} to longitude and latitude is known. In EPSG:3857, EPSG:4326 "
                    + "and CRS:84 the shapes can lie beside their real place, and nobody can say how far. Compare one "
                    + "known place with a base map. If it is off, publish a view that converts the table with "
                    + "ST_Transform, and check that one too."
            );
        }

        if (!operation.MissingGrids.IsEmpty)
        {
            yield return (
                OperationWarning.MissingGrid,
                $"A grid file is missing for the most exact conversion from {crs.Id} to longitude and latitude: "
                    + $"{Files(operation.MissingGrids)}. The server uses another one{Stated(operation.Accuracy)} for "
                    + "EPSG:3857, EPSG:4326 and CRS:84, and this version reads no grid files. If you need more "
                    + "accuracy, publish a view that converts the table with ST_Transform in a database that has the "
                    + "file."
            );
        }

        if (!operation.CoversLayer)
        {
            yield return (
                OperationWarning.OutsideOperation,
                "The conversion to longitude and latitude covers only a part of this layer: "
                    + $"\"{Short(operation.Name)}\" was made for a smaller area. Outside it, positions in EPSG:3857, "
                    + "EPSG:4326 and CRS:84 can be less exact. The server chooses by the middle of the layer's extent. "
                    + "If another region matters more, set extent for this layer. That changes the choice and also the "
                    + "box that clients zoom to."
            );
        }

        // An extent in the document is the operator's own.
        if (layer.Definition.Extent is null && layer.Facts.Extent is { } box && ReachesBeyond(box, crs.AreaOfUse))
        {
            yield return (
                OperationWarning.OutsideArea,
                $"Data lies beyond the area of {crs.Id}. This is normal when a whole country is kept in one zone. If "
                    + "not, look for rows in the wrong place or a wrong SRID. Such rows can make \"zoom to layer\" far "
                    + "too wide."
            );
        }
    }

    /// <summary>An estimated extent is widened by 5% on each side, so only what lies further out counts.</summary>
    private static bool ReachesBeyond(Box box, Box area)
    {
        double x = (box.MaxX - box.MinX) * 0.05,
            y = (box.MaxY - box.MinY) * 0.05;
        return area.MinX - box.MinX > x
            || box.MaxX - area.MaxX > x
            || area.MinY - box.MinY > y
            || box.MaxY - area.MaxY > y;
    }

    private static string Stated(double? accuracy) =>
        accuracy?.ToString("0.###", CultureInfo.InvariantCulture) is { } metres and not "0"
            ? $" (stated accuracy {metres} m)"
            : "";

    private static string Files(ImmutableArray<string> grids)
    {
        var named = string.Join(", ", grids.Take(MostGrids).Select(Short));
        var others = grids.Length - MostGrids;
        return others > 0 ? $"{named} and {SnapshotLoader.Counted(others, "other", "others")}" : named;
    }

    /// <summary>A name of the projection's database, cut without splitting a pair of surrogates.</summary>
    private static string Short(string name) =>
        name.Length <= LongestName ? name
        : char.IsHighSurrogate(name[LongestName - 1]) ? name[..(LongestName - 1)]
        : name[..LongestName];
}
