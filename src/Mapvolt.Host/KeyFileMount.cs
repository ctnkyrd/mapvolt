namespace Mapvolt.Host;

/// <summary>Finds whether the file of keys is a mount point of its own.</summary>
internal static class KeyFileMount
{
    // proc(5): id, parent, device, root, mount point, options, then fields up to a dash.
    private const int MountPointField = 4;

    /// <summary>Whether the path or its link target is a mount point in the text of <c>/proc/self/mountinfo</c>.</summary>
    public static bool IsAlone(string? mountInfo, string path, string? linkTarget)
    {
        if (string.IsNullOrEmpty(mountInfo))
        {
            return false;
        }
        var own = Path.GetFullPath(path);
        var target = linkTarget is null ? null : Path.GetFullPath(linkTarget);
        foreach (var line in mountInfo.EnumerateLines())
        {
            if (MountPoint(line) is { } point && (point == own || point == target))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The fifth field. The kernel writes a space, a tab, a line break and a backslash as <c>\040</c> and so on.</summary>
    private static string? MountPoint(ReadOnlySpan<char> line)
    {
        for (var field = 0; field < MountPointField; field++)
        {
            var space = line.IndexOf(' ');
            if (space < 0)
            {
                return null;
            }
            line = line[(space + 1)..];
        }
        var end = line.IndexOf(' ');
        var text = end < 0 ? line : line[..end];
        var point = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 3 < text.Length && IsOctal(text.Slice(i + 1, 3)))
            {
                point.Append((char)(((text[i + 1] - '0') << 6) | ((text[i + 2] - '0') << 3) | (text[i + 3] - '0')));
                i += 3;
            }
            else
            {
                point.Append(text[i]);
            }
        }
        return point.Length == 0 ? null : point.ToString();
    }

    private static bool IsOctal(ReadOnlySpan<char> digits) => !digits.ContainsAnyExceptInRange('0', '7');
}
