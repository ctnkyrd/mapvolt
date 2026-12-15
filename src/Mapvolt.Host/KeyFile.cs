using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>Why no line of the file can be judged.</summary>
internal enum KeyFileFault
{
    None,
    Missing,
    TooLarge,
    Unreadable,
    WritableByOthers,
}

/// <summary>What one read of the file gave: its whole content, or the reason why no line can be judged.</summary>
internal sealed record KeyFileRead(byte[]? Content, KeyFileFault Fault)
{
    public static KeyFileRead Of(byte[] content) => new(content, KeyFileFault.None);

    public static KeyFileRead Failed(KeyFileFault fault) => new(null, fault);
}

/// <summary>The file system as the file of keys sees it. Tests give scripted reads.</summary>
internal interface IKeyFileSystem
{
    /// <summary>
    /// Opens the path, follows links, reads the whole file up to <see cref="KeyFile.LargestBytes"/> and takes the mode
    /// from the open file. Never throws for a state of the file.
    /// </summary>
    KeyFileRead Read(string path);

    /// <summary>The text of <c>/proc/self/mountinfo</c>, or null where there is none.</summary>
    string? MountInfo();

    /// <summary>The full path that a link finally points to, or null if the path is no link.</summary>
    string? LinkTarget(string path);
}

/// <summary>The real file system.</summary>
internal sealed class KeyFileSystem : IKeyFileSystem
{
    public static KeyFileSystem Instance { get; } = new();

    public KeyFileRead Read(string path) => throw new NotImplementedException();

    public string? MountInfo() => throw new NotImplementedException();

    public string? LinkTarget(string path) => throw new NotImplementedException();
}

/// <summary>Finds whether the file of keys is a mount point of its own.</summary>
internal static class KeyFileMount
{
    /// <summary>Whether the path or its link target is a mount point in the text of <c>/proc/self/mountinfo</c>.</summary>
    public static bool IsAlone(string? mountInfo, string path, string? linkTarget) =>
        throw new NotImplementedException();
}

/// <summary>
/// The file <c>keys</c>, format 1. A thread of its own checks it by content: 1 s after the last check, and 100 ms
/// after a read that gave a new result, which applies only when the second read is equal. Lookups never wait for a read.
/// </summary>
internal sealed class KeyFile : IDisposable
{
    /// <summary>Environment variable that names the file.</summary>
    public const string Variable = "MAPVOLT_KEYS";

    /// <summary>Largest file that is read.</summary>
    public const int LargestBytes = 1024 * 1024;

    /// <summary>After this many reads that differ, the last one applies, with a warning.</summary>
    public const int DifferentReads = 5;

    public const string MountedAloneWarning =
        "The file keys is mounted alone. A revocation may not arrive. Mount its folder, or restart after each change.";

    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan SecondReadAfter = TimeSpan.FromMilliseconds(100);

    /// <summary>If no check has ended for this long, no key is valid.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);

    /// <summary>The first snapshot waits this long at most for <see cref="FirstResult"/>.</summary>
    public static readonly TimeSpan FirstResultLimit = TimeSpan.FromSeconds(10);

#pragma warning disable IDE0290, IDE0052 // a stub: the fields belong to the implementation
    private readonly string _path;
    private readonly IKeyFileSystem _files;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;

    public KeyFile(string path, IKeyFileSystem files, TimeProvider clock, ILogger logger)
    {
        _path = path;
        _files = files;
        _clock = clock;
        _logger = logger;
    }
#pragma warning restore IDE0290, IDE0052

    /// <summary>Completes when the first result applies, also one where no key is valid.</summary>
    public Task FirstResult => throw new NotImplementedException();

    /// <summary>Why the state is degraded, or null.</summary>
    public string? Problem => throw new NotImplementedException();

    /// <summary>Starts the thread that calls <see cref="Check"/> and then waits, on the clock, for the time it returns.</summary>
    public void Start() => throw new NotImplementedException();

    /// <summary>One check: read, judge, apply. Returns the time to wait before the next one.</summary>
    public TimeSpan Check() => throw new NotImplementedException();

    /// <summary>The client of a valid key, or null for a key that is not valid now.</summary>
    public string? ClientOf(ReadOnlySpan<char> key) => throw new NotImplementedException();

    public void Dispose() { }
}
