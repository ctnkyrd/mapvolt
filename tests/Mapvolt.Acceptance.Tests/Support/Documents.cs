namespace Mapvolt.Acceptance.Tests.Support;

internal static class Documents
{
    /// <summary>
    /// A document with one source on the test database. The lines of <paramref name="layers"/> start with two spaces,
    /// because they stand below <c>layers:</c>.
    /// </summary>
    public static string WithLayers(
        string layers,
        string settings = "",
        string variable = TestDatabase.Variable
    ) => $$"""
        version: 1
        {{settings}}
        sources:
          city: { type: postgis, connection: "env:{{variable}}" }
        layers:
        {{layers}}
        """;
}
