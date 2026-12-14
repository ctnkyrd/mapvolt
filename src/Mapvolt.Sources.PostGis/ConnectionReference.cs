namespace Mapvolt.Sources.PostGis;

/// <summary>Turns <c>env:NAME</c> and <c>file:/path</c> into the connection text. Null: there is nothing behind it.</summary>
public static class ConnectionReference
{
    private const int LargestFile = 64 * 1024;

    public static string? Resolve(string reference)
    {
        if (reference.StartsWith("env:", StringComparison.Ordinal))
        {
            return Environment.GetEnvironmentVariable(reference[4..]);
        }

        if (!reference.StartsWith("file:", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var file = new FileInfo(reference[5..]);
            return file.Exists && file.Length <= LargestFile ? File.ReadAllText(file.FullName).Trim() : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
