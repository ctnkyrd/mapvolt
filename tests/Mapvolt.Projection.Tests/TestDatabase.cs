namespace Mapvolt.Testing;

internal static class TestDatabase
{
    public const string Variable = "MAPVOLT_TEST_DB";

    /// <summary>Skips the test, with a reason, when no database is configured.</summary>
    public static string ConnectionString()
    {
        var text = Environment.GetEnvironmentVariable(Variable);
        Assert.SkipWhen(string.IsNullOrEmpty(text), $"{Variable} is not set, so there is no PostGIS to compare with.");
        return text!;
    }
}
