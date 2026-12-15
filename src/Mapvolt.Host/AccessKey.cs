namespace Mapvolt.Host;

/// <summary>
/// An access key: <c>mvk1_</c> and 43 characters for 32 random bytes from the system generator, 48 characters in all.
/// The file <c>keys</c> holds its SHA-256, never the key.
/// </summary>
internal static class AccessKey
{
    public const string Prefix = "mvk1_";

    public const int Length = 48;

    /// <summary>A new key from the random generator of the system.</summary>
    public static string New() => throw new NotImplementedException();

    /// <summary>Whether the text has the form of a key: the prefix and 43 characters of the alphabet.</summary>
    public static bool HasForm(ReadOnlySpan<char> text) => throw new NotImplementedException();

    /// <summary>SHA-256 of the key as ASCII text, once and without salt, in lower case hexadecimal as the file holds it.</summary>
    public static string HashOf(ReadOnlySpan<char> key) => throw new NotImplementedException();
}
