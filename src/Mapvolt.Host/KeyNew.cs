using System.Globalization;

namespace Mapvolt.Host;

/// <summary>
/// <c>mapvolt key new &lt;client&gt;</c>: a new key and the line of the file of keys that holds its hash. It writes no
/// file. The key is printed once and only here, never to the error stream.
/// </summary>
internal static class KeyNew
{
    public static string Text(string client, DateTimeOffset now)
    {
        var key = AccessKey.New();
        var hash = AccessKey.HashOf(key);
        var day = now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return $$"""
            Access key for {{client}}. It is shown once; only its hash goes into the file of keys:
            {{key}}

            Add this line to the file named by MAPVOLT_KEYS:
            {"id":"{{hash[..KeyLines.PrefixLength]}}","client":"{{client}}","sha256":"{{hash}}","created":"{{day}}"}

            """;
    }
}
