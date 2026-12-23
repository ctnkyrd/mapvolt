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
            var path = reference[5..];
            var file = new FileInfo(path);
            // A link says the length of its own text, so the file at its end is asked. A mounted secret is a link to a link.
            var end = file.LinkTarget is null ? file : file.ResolveLinkTarget(returnFinalTarget: true) as FileInfo;
            // A pipe or a device says 0, and to open a pipe waits for a writer that may never come.
            // Accepted: .NET misreads a "../" link below a linked folder, so a pipe behind exactly that is still opened.
            if (end is { Exists: true, Length: 0 })
            {
                return null;
            }

            using var stream = File.OpenRead(path);
            var bytes = new byte[LargestFile + 1]; // one more, to see that there is more
            var count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (count is 0 or > LargestFile)
            {
                return null;
            }

            using var reader = new StreamReader(new MemoryStream(bytes, 0, count)); // a byte order mark as ReadAllText
            return reader.ReadToEnd().Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
