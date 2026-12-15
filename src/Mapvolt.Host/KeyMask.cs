namespace Mapvolt.Host;

/// <summary>
/// No line that the program writes holds a key. The prefix of a key and everything after it that a key can hold is
/// replaced, so a key that was cut or pasted into a path, a name or a command line is hidden too.
/// </summary>
internal static class KeyMask
{
    private const string Hidden = AccessKey.Prefix + "***";

    /// <summary>The text itself, without a copy, when it holds no prefix.</summary>
    public static string Of(string text)
    {
        var at = text.IndexOf(AccessKey.Prefix, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return text;
        }
        var masked = new System.Text.StringBuilder(text.Length);
        var from = 0;
        while (at >= 0)
        {
            var end = at + AccessKey.Prefix.Length;
            while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] is '_' or '-'))
            {
                end++;
            }
            masked.Append(text, from, at - from).Append(Hidden);
            from = end;
            at = text.IndexOf(AccessKey.Prefix, end, StringComparison.OrdinalIgnoreCase);
        }
        return masked.Append(text, from, text.Length - from).ToString();
    }
}
