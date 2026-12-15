using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace Mapvolt.Host;

/// <summary>One line that is exactly format 1.</summary>
/// <param name="Number">Place in the file, from 1. Blank lines count.</param>
/// <param name="Hash">64 digits in lower case hexadecimal.</param>
/// <param name="ExpiresEnd">UTC ticks of the first moment when the key is no longer valid, or the largest value.</param>
internal readonly record struct KeyLine(int Number, string Hash, string Client, long ExpiresEnd, bool IsRevoked);

/// <summary>
/// The lines of one read of the file <c>keys</c>, format 1. Each line is a JSON object of strings with the names
/// <c>id</c>, <c>client</c>, <c>sha256</c>, <c>created</c> and optionally <c>expires</c>, <c>revoked</c>, <c>note</c>. A
/// line that is anything else is damaged, and it names the keys whose hash starts with the 12 digits after its
/// <c>"id":"</c> or <c>"sha256":"</c>. The reader is made for hostile input: it never throws, and a damaged line
/// costs no exception.
/// </summary>
internal sealed class KeyLines
{
    public const int NoteLength = 100;

    /// <summary>Longest name of a client, in characters.</summary>
    public const int ClientLength = 63;

    /// <summary>The digits of a hash that an id holds, and that a damaged line names.</summary>
    public const int PrefixLength = 12;

    private const int Id = 1;
    private const int Client = 2;
    private const int Sha256 = 4;
    private const int Created = 8;
    private const int Expires = 16;
    private const int Revoked = 32;
    private const int Note = 64;
    private const int Required = Id | Client | Sha256 | Created;

    private static readonly SearchValues<byte> LowerHex = SearchValues.Create("0123456789abcdef"u8);
    private static readonly SearchValues<byte> AnyHex = SearchValues.Create("0123456789abcdefABCDEF"u8);

    private KeyLines(KeyLine[] good, int[] damaged, HashSet<string> named)
    {
        Good = good;
        Damaged = damaged;
        Named = named;
    }

    /// <summary>The lines that are exactly format 1, in the order of the file.</summary>
    public KeyLine[] Good { get; }

    /// <summary>Numbers of the lines that are damaged, from the first.</summary>
    public int[] Damaged { get; }

    /// <summary>The first 12 digits, in lower case, of every key that a damaged line names.</summary>
    public HashSet<string> Named { get; }

    /// <summary>
    /// Reads the content. A byte order mark at the start is skipped, <c>\r</c> before <c>\n</c> is no part of a line,
    /// and a missing last newline is no fault.
    /// </summary>
    /// <returns>Null where the first line is not <c>{"format":1}</c>: then no line can be judged.</returns>
    public static KeyLines? Parse(ReadOnlySpan<byte> content)
    {
        content = content.StartsWith("﻿"u8) ? content[3..] : content;
        if (content.IsEmpty)
        {
            return null;
        }
        var good = new List<KeyLine>();
        var damaged = new List<int>();
        var named = new HashSet<string>(StringComparer.Ordinal);
        var clients = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var number = 1; !content.IsEmpty; number++)
        {
            var end = content.IndexOf((byte)'\n');
            var line = end < 0 ? content : content[..end];
            content = end < 0 ? default : content[(end + 1)..];
            line = line.EndsWith("\r"u8) ? line[..^1] : line;
            if (number == 1 && !IsFormat1(line))
            {
                return null;
            }
            if (number == 1 || Blank(line, 0) == line.Length)
            {
                continue;
            }
            if (TryLine(line, number, clients, out var entry))
            {
                good.Add(entry);
            }
            else
            {
                damaged.Add(number);
                Name(line, "\"id\""u8, named);
                Name(line, "\"sha256\""u8, named);
            }
        }
        return new KeyLines([.. good], [.. damaged], named);
    }

    private static bool IsFormat1(ReadOnlySpan<byte> line)
    {
        var i = 0;
        return Take(line, ref i, (byte)'{')
            && Text(line, ref i, out var name, out _)
            && name.SequenceEqual("format"u8)
            && Take(line, ref i, (byte)':')
            && Take(line, ref i, (byte)'1')
            && Take(line, ref i, (byte)'}')
            && Blank(line, i) == line.Length;
    }

    private static bool TryLine(
        ReadOnlySpan<byte> line,
        int number,
        Dictionary<string, string> clients,
        out KeyLine entry
    )
    {
        entry = default;
        if (!Utf8.IsValid(line))
        {
            return false;
        }
        ReadOnlySpan<byte> id = default,
            hash = default,
            created = default,
            expires = default,
            revoked = default,
            client = default,
            note = default;
        bool clientEscaped = false,
            noteEscaped = false;
        var seen = 0;
        var i = 0;
        if (!Take(line, ref i, (byte)'{'))
        {
            return false;
        }
        do
        {
            if (
                !Text(line, ref i, out var name, out var nameEscaped)
                || nameEscaped
                || !Take(line, ref i, (byte)':')
                || !Text(line, ref i, out var value, out var escaped)
            )
            {
                return false;
            }
            var bit = BitOf(name);
            if (bit == 0 || (seen & bit) != 0 || (escaped && bit is not (Client or Note)))
            {
                return false;
            }
            seen |= bit;
            switch (bit)
            {
                case Id:
                    id = value;
                    break;
                case Client:
                    client = value;
                    clientEscaped = escaped;
                    break;
                case Sha256:
                    hash = value;
                    break;
                case Created:
                    created = value;
                    break;
                case Expires:
                    expires = value;
                    break;
                case Revoked:
                    revoked = value;
                    break;
                default:
                    note = value;
                    noteEscaped = escaped;
                    break;
            }
        } while (Take(line, ref i, (byte)','));
        if (!Take(line, ref i, (byte)'}') || Blank(line, i) != line.Length || (seen & Required) != Required)
        {
            return false;
        }

        var end = long.MaxValue;
        if ((seen & Expires) != 0)
        {
            if (!IsDay(expires, out var day))
            {
                return false;
            }
            end = (day + 1L) * TimeSpan.TicksPerDay;
        }
        if (
            hash.Length != AccessKey.HashLength
            || hash.ContainsAnyExcept(LowerHex)
            || !id.SequenceEqual(hash[..PrefixLength])
            || !IsDay(created, out _)
            || ((seen & Revoked) != 0 && !IsDay(revoked, out _))
            || ((seen & Note) != 0 && !IsNote(note, noteEscaped))
            || Decode(client, clientEscaped) is not { } name1
            || !IsClientName(name1)
        )
        {
            return false;
        }
        entry = new KeyLine(
            number,
            Encoding.ASCII.GetString(hash),
            clients.TryGetValue(name1, out var shared) ? shared : clients[name1] = name1,
            end,
            (seen & Revoked) != 0
        );
        return true;
    }

    private static int BitOf(ReadOnlySpan<byte> name) =>
        name.SequenceEqual("id"u8) ? Id
        : name.SequenceEqual("client"u8) ? Client
        : name.SequenceEqual("sha256"u8) ? Sha256
        : name.SequenceEqual("created"u8) ? Created
        : name.SequenceEqual("expires"u8) ? Expires
        : name.SequenceEqual("revoked"u8) ? Revoked
        : name.SequenceEqual("note"u8) ? Note
        : 0;

    /// <summary>
    /// A string after spaces and tabs. An escape is only noted: <see cref="Decode"/> reads it. A control character
    /// ends the search.
    /// </summary>
    private static bool Text(ReadOnlySpan<byte> line, scoped ref int i, out ReadOnlySpan<byte> text, out bool escaped)
    {
        text = default;
        escaped = false;
        if (!Take(line, ref i, (byte)'"'))
        {
            return false;
        }
        var start = i;
        for (; i < line.Length; i++)
        {
            if (line[i] == (byte)'"')
            {
                text = line[start..i++];
                return true;
            }
            if (line[i] < 0x20)
            {
                return false;
            }
            if (line[i] == (byte)'\\')
            {
                escaped = true;
                i++;
            }
        }
        return false;
    }

    /// <summary>The text of a string, or null for an escape that JSON does not know.</summary>
    private static string? Decode(ReadOnlySpan<byte> raw, bool escaped)
    {
        var text = Encoding.UTF8.GetString(raw);
        if (!escaped)
        {
            return text;
        }
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\')
            {
                result.Append(text[i]);
                continue;
            }
            i++;
            switch (i < text.Length ? text[i] : '\0')
            {
                case '"' or '\\' or '/':
                    result.Append(text[i]);
                    break;
                case 'b':
                    result.Append('\b');
                    break;
                case 'f':
                    result.Append('\f');
                    break;
                case 'n':
                    result.Append('\n');
                    break;
                case 'r':
                    result.Append('\r');
                    break;
                case 't':
                    result.Append('\t');
                    break;
                case 'u'
                    when text.Length - i > 4
                        && ushort.TryParse(
                            text.AsSpan(i + 1, 4),
                            NumberStyles.AllowHexSpecifier,
                            CultureInfo.InvariantCulture,
                            out var unit
                        ):
                    result.Append((char)unit);
                    i += 4;
                    break;
                default:
                    return null;
            }
        }
        return result.ToString();
    }

    private static bool IsNote(ReadOnlySpan<byte> raw, bool escaped)
    {
        if (escaped)
        {
            return Decode(raw, escaped: true) is { } text && text.EnumerateRunes().Count() <= NoteLength;
        }
        // The bytes that continue no character: one for each character.
        var count = 0;
        foreach (var b in raw)
        {
            count += (b & 0xC0) == 0x80 ? 0 : 1;
        }
        return count <= NoteLength;
    }

    /// <summary>The rule for the names of layers, <c>[A-Za-z_][A-Za-z0-9_-]*</c>: names share one name space.</summary>
    private static bool IsClientName(string name) =>
        name.Length is > 0 and <= ClientLength
        && (char.IsAsciiLetter(name[0]) || name[0] == '_')
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    /// <summary>A real day as <c>YYYY-MM-DD</c>. <paramref name="number"/> counts the days from 0001-01-01.</summary>
    private static bool IsDay(ReadOnlySpan<byte> text, out int number)
    {
        number = 0;
        if (text.Length != 10 || text[4] != (byte)'-' || text[7] != (byte)'-')
        {
            return false;
        }
        if (!(Number(text[..4], out var year) && Number(text[5..7], out var month) && Number(text[8..], out var day)))
        {
            return false;
        }
        if (year < 1 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
        {
            return false;
        }
        number = new DateOnly(year, month, day).DayNumber;
        return true;
    }

    private static bool Number(ReadOnlySpan<byte> digits, out int number)
    {
        number = 0;
        foreach (var d in digits)
        {
            if (d is < (byte)'0' or > (byte)'9')
            {
                return false;
            }
            number = number * 10 + (d - '0');
        }
        return true;
    }

    /// <summary>The place after spaces and tabs from <paramref name="from"/>.</summary>
    private static int Blank(ReadOnlySpan<byte> line, int from)
    {
        while (from < line.Length && line[from] is (byte)' ' or (byte)'\t')
        {
            from++;
        }
        return from;
    }

    /// <summary>Takes the byte after spaces and tabs, if it is there.</summary>
    private static bool Take(ReadOnlySpan<byte> line, ref int i, byte b)
    {
        var at = Blank(line, i);
        if (at < line.Length && line[at] == b)
        {
            i = at + 1;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Adds the 12 digits after each place of <paramref name="field"/> of a damaged line, with a colon and a quote
    /// before them. Spaces and tabs may stand between, so that a damaged line cannot hide the key it names by its
    /// spacing. An upper case digit names the same key.
    /// </summary>
    private static void Name(ReadOnlySpan<byte> line, ReadOnlySpan<byte> field, HashSet<string> named)
    {
        for (var from = 0; line[from..].IndexOf(field) is var at and >= 0; from += at + field.Length)
        {
            var i = from + at + field.Length;
            if (Take(line, ref i, (byte)':') && Take(line, ref i, (byte)'"') && line.Length - i >= PrefixLength)
            {
                var digits = line.Slice(i, PrefixLength);
                if (!digits.ContainsAnyExcept(AnyHex))
                {
                    named.Add(Encoding.ASCII.GetString(digits).ToLowerInvariant());
                }
            }
        }
    }
}
