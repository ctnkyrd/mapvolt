using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Mapvolt.Config;

/// <summary>
/// Names, limits and formats of the files in a revision directory, in one place so that the reader and the writer
/// cannot drift apart. Names in messages are relative to the directory and use a forward slash, never an absolute path.
/// </summary>
internal static class RevisionFiles
{
    public const int Format = 1;
    public const int MaxAuthorLength = 100;
    public const long MaxDocumentBytes = 16L * 1024 * 1024;
    public const long MaxFactsBytes = 64L * 1024;
    public const long MaxActiveBytes = 32;
    public const string Active = "active";
    public const string Lock = "lock";
    public const string Folder = "revisions";
    public const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    public const UnixFileMode OwnerFolder = OwnerOnly | UnixFileMode.UserExecute;

    private const string Stamp = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    /// <summary>Strict, so that a lone surrogate is an error and never becomes a question mark in a stored file.</summary>
    public static readonly UTF8Encoding Utf8 = new(false, true);

    private static readonly JsonDocumentOptions ReadOptions = new() { MaxDepth = 16 };

    public static string Yaml(long number) => $"{Folder}/{Name(number)}.yaml";

    public static string Json(long number) => $"{Folder}/{Name(number)}.json";

    public static string Hash(ReadOnlySpan<byte> content) => Convert.ToHexStringLower(SHA256.HashData(content));

    public static string Name(long number) => number.ToString("D6", CultureInfo.InvariantCulture);

    /// <summary>The number in any name of the revision folder, also of a leftover: the digits before the first dot.</summary>
    public static long? NumberOfAnyFile(string name)
    {
        var digits = name.AsSpan(0, Math.Max(name.IndexOf('.', StringComparison.Ordinal), 0));
        return
            digits.Length > 0
            && digits.IndexOfAnyExceptInRange('0', '9') < 0
            && long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
    }

    /// <summary>The number of a file that belongs to a stored revision: exactly <c>000042.json</c>.</summary>
    public static long? NumberOfFactsFile(string name) =>
        name.EndsWith(".json", StringComparison.Ordinal)
        && NumberOfAnyFile(name) is { } number
        && name == $"{Name(number)}.json"
            ? number
            : null;

    /// <summary>An invalid author is a mistake of the caller. The message never repeats the author.</summary>
    public static void CheckAuthor(string? author)
    {
        if (author is not null && AuthorProblem(author) is { } problem)
        {
            throw new ArgumentException(problem, nameof(author));
        }
    }

    /// <summary>The same rules for a name that is written and for one that is read: a file anyone can change.</summary>
    private static string? AuthorProblem(string author)
    {
        if (author.Length > MaxAuthorLength)
        {
            return $"The author has {author.Length} characters, more than the limit of {MaxAuthorLength}. Use a shorter name or none.";
        }

        foreach (var character in author)
        {
            if (
                char.GetUnicodeCategory(character)
                is UnicodeCategory.Control
                    or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator
            )
            {
                return "The author has a control character. Use a plain name or none.";
            }
        }

        try
        {
            _ = Utf8.GetByteCount(author);
            return null;
        }
        catch (EncoderFallbackException)
        {
            return "The author is not valid text. Use a plain name or none.";
        }
    }

    /// <summary>The time to the second, in UTC: what the file keeps, so that what is stored equals what is read.</summary>
    public static DateTimeOffset ToSecond(DateTimeOffset time) =>
        new(time.UtcTicks - (time.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);

    public static byte[] WriteFacts(RevisionFacts facts)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("format", Format);
            writer.WriteNumber("number", facts.Number);
            writer.WriteString("created", facts.Created.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture));
            writer.WriteString("author", facts.Author);
            WriteNumberOrNull(writer, "parent", facts.Parent);
            WriteNumberOrNull(writer, "content_of", facts.ContentOf);
            writer.WriteString("sha256", facts.Sha256);
            writer.WriteEndObject();
        }

        buffer.Write("\n"u8);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Reads the facts of revision <paramref name="number"/>. The hash of the document is not compared here. Fields that
    /// this server does not know are ignored, so a new optional field does not break an old server. A higher
    /// <c>format</c> is checked before everything else, because then the other fields may mean something else.
    /// </summary>
    public static (RevisionFacts? Facts, RevisionError? Error) ReadFacts(ReadOnlySpan<byte> content, long number)
    {
        var file = Json(number);
        RevisionError Damaged(string reason) => new(RevisionProblem.Damaged, $"{file} is damaged: {reason}.");
        try
        {
            using var document = JsonDocument.Parse(content.ToArray(), ReadOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, Damaged("it is not a JSON object"));
            }

            if (!Whole(root, "format", out var format) || format < 1)
            {
                return (null, Damaged("the field \"format\" is missing or not a whole number of 1 or more"));
            }

            if (format > Format)
            {
                return (
                    null,
                    new RevisionError(
                        RevisionProblem.Newer,
                        $"{file} has format {format}, but this server reads format {Format} and older. Use a newer server, or an older revision."
                    )
                );
            }

            if (!Whole(root, "number", out var written) || written != number)
            {
                return (null, Damaged($"the field \"number\" is not {number}"));
            }

            if (
                !root.TryGetProperty("created", out var created)
                || created.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParseExact(
                    created.GetString(),
                    Stamp,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var time
                )
            )
            {
                return (null, Damaged("the field \"created\" is missing or not a time like 2026-12-13T14:02:11Z"));
            }

            if (!Optional(root, "author", JsonValueKind.String, out var author))
            {
                return (null, Damaged("the field \"author\" is not a text"));
            }

            if (!Link(root, "parent", required: true, out var parent) || !Link(root, "content_of", false, out var of))
            {
                return (null, Damaged("the field \"parent\" or \"content_of\" is not null or a revision number"));
            }

            if (
                !root.TryGetProperty("sha256", out var sha)
                || sha.ValueKind != JsonValueKind.String
                || sha.GetString() is not { } hash
            )
            {
                return (null, Damaged("the field \"sha256\" is missing or not a text"));
            }

            var name = author?.GetString();
            if (name is not null && AuthorProblem(name) is not null)
            {
                return (null, Damaged("the field \"author\" is longer than 100 characters or has a control character"));
            }

            return (new RevisionFacts(number, time, name, parent, of, hash), null);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // JsonException: not JSON, or nested deeper than 16 levels. InvalidOperationException: a text with a lone
            // surrogate. Anyone with access to the volume can write such a file, so it is a value and not a crash.
            return (null, Damaged("it is not valid JSON"));
        }
    }

    /// <summary>
    /// A file of at most <paramref name="limit"/> bytes. A missing file, a file that is too large or empty, and a folder or
    /// a broken link in its place are values: they are damage, and one of them must not hide the whole history. A missing
    /// permission is thrown, because a repair on top of it would lose what the file says.
    /// </summary>
    public static FileContent ReadLimited(string path, long limit)
    {
        try
        {
            // Before the open: that of a pipe waits for a writer that may never come. A pipe or a device says that its
            // length is 0. A link says the length of its own text, so the file at its end is asked.
            var file = new FileInfo(path);
            var end = file.LinkTarget is null ? file : file.ResolveLinkTarget(returnFinalTarget: true) as FileInfo;
            if (end is { Exists: true, Length: 0 })
            {
                return new FileContent(null, FileState.Unusable);
            }

            using var stream = new FileStream(
                path,
                new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.ReadWrite | FileShare.Delete, // never None: readers must not block each other
                    BufferSize = 0,
                }
            );
            if (stream.Length > limit)
            {
                return new FileContent(null, FileState.TooLarge);
            }

            var bytes = new byte[stream.Length];
            var count = 0;
            while (count < bytes.Length && stream.Read(bytes, count, bytes.Length - count) is > 0 and var read)
            {
                count += read;
            }

            return new FileContent(count == bytes.Length ? bytes : bytes[..count], FileState.Read);
        }
        catch (Exception exception)
            when (exception is FileNotFoundException or IOException && new FileInfo(path).LinkTarget is not null)
        {
            // The path is a link that leads nowhere or to itself. That is damage, and not a file that is missing.
            return new FileContent(null, FileState.Unusable);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new FileContent(null, FileState.Missing);
        }
        catch (UnauthorizedAccessException) when (Directory.Exists(path))
        {
            return new FileContent(null, FileState.Unusable); // .NET says "access denied" for a folder
        }
    }

    /// <summary>
    /// Creates a file that must not exist yet, writes it and flushes it to the disk before it is closed. If that fails, the
    /// file goes: on a full disk the rest of it would take the space that the next try needs.
    /// </summary>
    public static void WriteFlushed(string path, ReadOnlySpan<byte> content, Action<FileStream> flush)
    {
        using var stream = new FileStream(
            path,
            Options(FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)
        );
        // Not around the open: a file that is there already belongs to somebody else.
        try
        {
            stream.Write(content);
            flush(stream);
        }
        catch
        {
            Discard(path);
            throw;
        }
    }

    /// <summary>
    /// Deletes a file that this process has just created and that no reader knows. If that fails too, the first error is
    /// the one to tell, and the file is a leftover as after a kill.
    /// </summary>
    public static void Discard(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The caller is about to throw what went wrong first.
        }
    }

    /// <summary>
    /// Opens a finished file again and flushes it. .NET cannot flush a directory, so this is the second flush: on the
    /// usual file systems it also writes the rename of the file, but no standard promises it.
    /// </summary>
    public static void FlushAgain(string path)
    {
        using SafeFileHandle handle = File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete
        );
        RandomAccess.FlushToDisk(handle);
    }

    /// <summary>Options for a file that only its owner may read. The mode counts when the file is created.</summary>
    public static FileStreamOptions Options(FileMode mode, FileAccess access, FileShare share)
    {
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = access,
            Share = share,
            BufferSize = 0,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = OwnerOnly;
        }

        return options;
    }

    /// <summary>
    /// Creates a folder that only its owner may use. Fine if it is there. Missing parent folders above it get the
    /// default mode (0755 here, measured); only the last one gets 0700.
    /// </summary>
    public static void CreateFolder(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, OwnerFolder);
        }
    }

    private static void WriteNumberOrNull(Utf8JsonWriter writer, string name, long? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static bool Whole(JsonElement root, string name, out long value)
    {
        value = 0;
        return root.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt64(out value);
    }

    /// <summary>A field that may be missing or null. False: it is there with another type.</summary>
    private static bool Optional(JsonElement root, string name, JsonValueKind kind, out JsonElement? element)
    {
        element = null;
        if (!root.TryGetProperty(name, out var found) || found.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        element = found;
        return found.ValueKind == kind;
    }

    private static bool Link(JsonElement root, string name, bool required, out long? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var element))
        {
            return !required;
        }

        if (element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        var ok = Whole(root, name, out var number) && number >= 1;
        value = ok ? number : null;
        return ok;
    }
}

/// <summary>What <see cref="RevisionFiles.ReadLimited"/> found.</summary>
internal readonly record struct FileContent(byte[]? Bytes, FileState State);

internal enum FileState
{
    Read,
    Missing,
    TooLarge,
    Unusable,
}
