using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Mapvolt.Host;

/// <summary>
/// An access key: <c>mvk1_</c> and 43 characters for 32 random bytes from the system generator, 48 characters in all.
/// The file <c>keys</c> holds its SHA-256, never the key.
/// </summary>
internal static class AccessKey
{
    public const string Prefix = "mvk1_";

    public const int Length = 48;

    /// <summary>Characters of a hash in hexadecimal: 32 bytes.</summary>
    public const int HashLength = 64;

    private const int RandomBytes = 32;

    // Base64url without padding, so that a key is safe in a URL and in a shell.
    private static readonly SearchValues<char> Alphabet = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_"
    );

    /// <summary>A new key from the random generator of the system.</summary>
    public static string New() => Prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(RandomBytes));

    /// <summary>Whether the text has the form of a key: the prefix and 43 characters of the alphabet.</summary>
    public static bool HasForm(ReadOnlySpan<char> text) =>
        text.Length == Length
        && text.StartsWith(Prefix, StringComparison.Ordinal)
        && !text[Prefix.Length..].ContainsAnyExcept(Alphabet);

    /// <summary>SHA-256 of the key as ASCII text, once and without salt, in lower case hexadecimal as the file holds it.</summary>
    public static string HashOf(ReadOnlySpan<char> key)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(key.ToString()));
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// The same as <see cref="HashOf"/> for a text that <see cref="HasForm"/> accepts, without a heap allocation: the
    /// path of every request that carries a key.
    /// </summary>
    /// <param name="key">A text of the form of a key.</param>
    /// <param name="hash">At least <see cref="HashLength"/> characters.</param>
    public static void HashInto(ReadOnlySpan<char> key, Span<char> hash)
    {
        Span<byte> ascii = stackalloc byte[Length];
        Span<byte> digest = stackalloc byte[RandomBytes];
        Encoding.ASCII.GetBytes(key, ascii);
        SHA256.HashData(ascii, digest);
        Convert.TryToHexStringLower(digest, hash, out _);
    }
}
