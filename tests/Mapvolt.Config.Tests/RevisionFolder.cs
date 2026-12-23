using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Mapvolt.Config.Tests;

/// <summary>
/// A revision directory of its own for one test, removed at the end. Besides the store it writes files by hand, in
/// the fixed format, so a test does not depend on what the store itself wrote.
/// </summary>
internal sealed class RevisionFolder : IDisposable
{
    public const string Created = "2026-12-13T14:02:11Z";

    public RevisionFolder()
    {
        Path = Directory.CreateTempSubdirectory("mapvolt-revisions-").FullName;
    }

    public string Path { get; }

    public static bool HasModes => !OperatingSystem.IsWindows();

    public RevisionStore Open(TimeProvider? time = null) => new(Path, time);

    public string File(string relative) => System.IO.Path.Combine(Path, relative);

    public static string Yaml(long number) => Name(number) + ".yaml";

    public static string Json(long number) => Name(number) + ".json";

    /// <summary>A small valid document. The mark stands in a comment and in a value.</summary>
    public static string Text(string mark) => $"# {mark}\nversion: 1\nserver:\n  title: {mark}   # the title\n";

    public static ConfigurationDocument Document(string text)
    {
        var result = ConfigurationDocument.Parse(text);
        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        return result.Document;
    }

    public static RevisionWriter Writer(RevisionStore store)
    {
        var result = store.TryOpenWriter();
        Assert.Null(result.Error);
        Assert.NotNull(result.Writer);
        return result.Writer;
    }

    /// <summary>Stores a small document on what is active now. It must work.</summary>
    public RevisionFacts Store(RevisionWriter writer, string mark, string? author = null) =>
        Stored(writer.Store(Document(Text(mark)), Open().ReadActive(), author));

    /// <summary>Stores a small document and activates it. Both must work.</summary>
    public RevisionFacts Apply(RevisionWriter writer, string mark, string? author = null)
    {
        var facts = Store(writer, mark, author);
        Activated(writer.Activate(facts.Number));
        Assert.Equal(new ActiveRevision(facts.Number, false), Open().ReadActive());
        return facts;
    }

    /// <summary>Applies documents with the marks "one", "two" and so on, and gives the lock back.</summary>
    public void ApplyMany(params string[] marks)
    {
        using var writer = Writer(Open());
        foreach (var mark in marks)
        {
            Apply(writer, mark);
        }
    }

    public static RevisionFacts Stored(StoreResult result)
    {
        Assert.Null(result.Error);
        Assert.NotNull(result.Stored);
        return result.Stored;
    }

    public static void Activated(ActivateResult result)
    {
        Assert.Null(result.Error);
        Assert.Null(result.Warning);
    }

    public static RevisionError Refused(RevisionProblem kind, RevisionError? error)
    {
        Assert.NotNull(error);
        Assert.Equal(kind, error.Kind);
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
        return error;
    }

    public Revision Read(long number)
    {
        var result = Open().Read(number);
        Assert.Null(result.Error);
        Assert.NotNull(result.Revision);
        return result.Revision;
    }

    public void Write(string relative, string content) => Write(relative, Encoding.UTF8.GetBytes(content));

    public void Write(string relative, byte[] content)
    {
        var file = File(relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        System.IO.File.WriteAllBytes(file, content);
    }

    /// <summary>Writes both files of a revision by hand, in the fixed format.</summary>
    public void WriteRevision(long number, long? parent, string text)
    {
        Write(Yaml(number), text);
        Write(Json(number), Facts(number, parent, Hash(text)));
    }

    public static string Facts(long number, long? parent, string sha256, string author = "\"ayse\"") => $$"""
        { "format": 1, "number": {{Plain(number)}}, "created": "{{Created}}", "author": {{author}},
          "parent": {{(parent is { } p ? Plain(p) : "null")}}, "content_of": null, "sha256": "{{sha256}}" }
        """;

    public static string Hash(string text) => Hash(Encoding.UTF8.GetBytes(text));

    public static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>Every file with its content, except the lock and the socket. Two equal results: nothing was written.</summary>
    public string[] Content() =>
        [
            .. Directory
                .EnumerateFiles(Path, "*", SearchOption.AllDirectories)
                .Select(file => (Name: System.IO.Path.GetRelativePath(Path, file).Replace('\\', '/'), File: file))
                .Where(entry => entry.Name is not ("lock" or "admin/socket"))
                .OrderBy(entry => entry.Name, StringComparer.Ordinal)
                .Select(entry => $"{entry.Name} {Hash(System.IO.File.ReadAllBytes(entry.File))}"),
        ];

    public void Dispose()
    {
        if (HasModes)
        {
            // A test may have failed while a folder was read-only.
            SetMode(Path, writable: true);
            foreach (var folder in Directory.EnumerateDirectories(Path, "*", SearchOption.AllDirectories))
            {
                SetMode(folder, writable: true);
            }
        }

        Directory.Delete(Path, recursive: true);
    }

    public static void SetMode(string folder, bool writable)
    {
        if (!OperatingSystem.IsWindows())
        {
            var mode = UnixFileMode.UserRead | UnixFileMode.UserExecute;
            System.IO.File.SetUnixFileMode(folder, writable ? mode | UnixFileMode.UserWrite : mode);
        }
    }

    public void SetReadable(string relative, bool readable)
    {
        if (!OperatingSystem.IsWindows())
        {
            var mode = readable ? UnixFileMode.UserRead | UnixFileMode.UserWrite : UnixFileMode.None;
            System.IO.File.SetUnixFileMode(File(relative), mode);
        }
    }

    public UnixFileMode Mode(string relative) =>
        OperatingSystem.IsWindows() ? UnixFileMode.None : System.IO.File.GetUnixFileMode(File(relative));

    private static string Name(long number) => "revisions/" + number.ToString("D6", CultureInfo.InvariantCulture);

    private static string Plain(long number) => number.ToString(CultureInfo.InvariantCulture);
}

/// <summary>A clock that stands still.</summary>
internal sealed class StoppedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
