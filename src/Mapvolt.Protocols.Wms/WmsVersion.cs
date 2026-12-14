namespace Mapvolt.Protocols.Wms;

/// <summary>The two versions that are spoken, for maps and for Capabilities.</summary>
internal enum WmsVersion
{
    V130,
    V111,
}

internal static class WmsVersions
{
    /// <summary>
    /// The version of the Capabilities for the version a client asks for (OGC 06-042, 6.2.4; OGC 01-068r3, 6.1.4).
    /// Nothing: the highest. An unknown one: the highest below it, or the lowest if there is none below.
    /// With two versions that is one question: is it below 1.3.0? The standard has no rule for a text that is not
    /// a version. It gets 1.3.0, and the document names its version. GetMap never comes here: it does not guess.
    /// </summary>
    public static WmsVersion Negotiate(string? asked) =>
        asked is not null && TryRead(asked, out var version) && version.CompareTo((1, 3, 0)) < 0
            ? WmsVersion.V111
            : WmsVersion.V130;

    /// <summary>One to three numbers between points; a missing one is 0. Compared as numbers: 1.10.0 is above 1.3.0.</summary>
    private static bool TryRead(string text, out (int, int, int) version)
    {
        Span<int> numbers = [0, 0, 0];
        version = default;
        var count = 0;
        foreach (var range in text.AsSpan().Split('.'))
        {
            var part = text.AsSpan(range);
            if (count == numbers.Length || part.IsEmpty || part.ContainsAnyExceptInRange('0', '9'))
            {
                return false;
            }
            // Digits only, so the one way to fail is a number too large for int. It is above every version we know.
            numbers[count++] = int.TryParse(part, out var number) ? number : int.MaxValue;
        }
        version = (numbers[0], numbers[1], numbers[2]);
        return true;
    }
}
