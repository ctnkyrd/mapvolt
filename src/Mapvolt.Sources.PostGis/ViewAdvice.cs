namespace Mapvolt.Sources.PostGis;

/// <summary>
/// How a text advises a view. A view reads its table with the rights of its owner, so without security_invoker, or with
/// every column named, a published view shows what is closed to the server. Never advise a wider right on the table.
/// </summary>
internal static class ViewAdvice
{
    /// <summary>The end of every such text.</summary>
    public const string End =
        "Keep security_invoker: the view then shows only what that user may read in the table. PostgreSQL 14 and older do "
        + "not know it. Leave WITH (...) out there, and name only columns whose every row may be public, because the view "
        + "then also shows rows and columns that are closed to that user";

    /// <summary>To follow "create". <paramref name="shape"/> is the geometry of the view, <paramref name="more"/> a last step.</summary>
    public static string View(string shape, string more = "") =>
        "a view WITH (security_invoker = true) that names a key, only the other columns that may be public, and "
        + $"{shape}. Create an index on the same expression on the table. Grant the user of the connection SELECT on the "
        + $"view, and use the view as table{more}. {End}";
}
