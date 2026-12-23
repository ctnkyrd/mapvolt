using System.Collections.Immutable;
using System.Globalization;

namespace Mapvolt.Config;

/// <summary>
/// The revisions in one directory. Reading needs no lock: every file is written once, and <c>active</c> is replaced
/// by a rename, so a reader sees the old or the new file and never a half. Writing goes through
/// <see cref="TryOpenWriter"/>. The file operations that this class relies on are: create a file that must not
/// exist, flush a file, rename within one folder (with and without replacing), and a lock on a file. It never deletes a
/// revision. It deletes only a leftover temporary pointer of the exact name that <see cref="RevisionWriter.Activate"/>
/// is about to use, and what a write has just created and could not finish.
/// </summary>
public sealed class RevisionStore(string directory, TimeProvider? time = null)
{
    // A Docker Desktop folder can hide a file for a moment while it is replaced. Five tries 10 ms apart cover 40 ms.
    private const int ActiveTries = 5;
    private static readonly TimeSpan ActivePause = TimeSpan.FromMilliseconds(10);

    private readonly string _root = string.IsNullOrWhiteSpace(directory)
        ? throw new ArgumentException("The revision directory is empty. Give the path of a folder.", nameof(directory))
        : directory;

    /// <summary>
    /// The second flush of a finished file, used by <see cref="RevisionWriter"/>. A test replaces it to make that flush
    /// fail on every system, because no portable permission rule can.
    /// </summary>
    internal Action<string> SecondFlush { get; init; } = RevisionFiles.FlushAgain;

    /// <summary>
    /// The flush of a new file while it is written, used by <see cref="RevisionWriter"/>. A test replaces it to make a file
    /// fail that is there and not finished, as on a full disk.
    /// </summary>
    internal Action<FileStream> FirstFlush { get; init; } = stream => stream.Flush(flushToDisk: true);

    internal DateTimeOffset Now => (time ?? TimeProvider.System).GetUtcNow();

    internal string Path(string relative) => System.IO.Path.Combine(_root, relative);

    /// <summary>
    /// What <c>active</c> says. A missing file is read again a few times first. If it stays missing, nothing is active,
    /// unless a stored revision has a parent or cannot be read: then something may have been active once and the pointer is
    /// lost, which is damage.
    /// An empty or unreadable file is damage at once. A number whose files are lost is returned: <see cref="Read"/>
    /// reports that. Permission errors are thrown.
    /// </summary>
    public ActiveRevision ReadActive()
    {
        for (var attempt = 1; ; attempt++)
        {
            var file = RevisionFiles.ReadLimited(Path(RevisionFiles.Active), RevisionFiles.MaxActiveBytes);
            if (file.State != FileState.Missing)
            {
                return FromFile(file);
            }

            if (attempt == ActiveTries)
            {
                if (!HasParentOrIsUnreadableAbove(0))
                {
                    return new ActiveRevision(null, false);
                }

                // The scan takes time. A reader beside the first two applies can see the file missing and the first
                // revision with a parent a moment later (once in 500 rounds, measured), so the pointer is read once more.
                var again = RevisionFiles.ReadLimited(Path(RevisionFiles.Active), RevisionFiles.MaxActiveBytes);
                return again.State == FileState.Missing ? new ActiveRevision(null, true) : FromFile(again);
            }

            Thread.Sleep(ActivePause);
        }
    }

    /// <summary>
    /// Whether <c>active</c> is a folder, or a link to one. <see cref="ReadActive"/> calls that damage too, but nothing can
    /// replace it: the operator has to remove it. False also if this process may not look.
    /// </summary>
    public bool ActiveIsFolder() => Directory.Exists(Path(RevisionFiles.Active));

    /// <summary>Reads one revision and checks size, format, number and hash. A missing permission is thrown.</summary>
    public RevisionResult Read(long number)
    {
        var (facts, text, error) = Load(number, keepText: true);
        return new RevisionResult(facts is null ? null : new Revision(facts, text!), error);
    }

    /// <summary>
    /// All revisions, newest first, damaged ones with their error. Every revision is read and its hash checked, one
    /// after the other, and only number, facts and error are kept, so the memory does not grow with the history. The
    /// time does. A file without the permission to read it gives an entry with an error.
    /// </summary>
    public ImmutableArray<RevisionEntry> List()
    {
        // Active first, then the revisions. An apply during the list then makes the list a little old, but every
        // revision that this active one stands on is in it. The other order can lose the end of the chain.
        var active = ReadActive();
        var numbers = FactsFiles().Concat(active.Number is { } lost ? [lost] : []).Distinct().OrderDescending();
        var loaded = new List<(long Number, RevisionFacts? Facts, RevisionError? Error)>();
        foreach (var number in numbers)
        {
            try
            {
                var (facts, _, error) = Load(number, keepText: false);
                loaded.Add((number, facts, error));
            }
            catch (UnauthorizedAccessException)
            {
                var error = new RevisionError(
                    RevisionProblem.Damaged,
                    $"Revision {number} cannot be read: this process has no permission for {RevisionFiles.Json(number)} or {RevisionFiles.Yaml(number)}."
                );
                loaded.Add((number, null, error));
            }
        }

        // A revision is activated only while its parent is active. So what was ever active lies on the chain of parents
        // from the active one back to the last root, a revision without a parent. What came before a root (a repair) or
        // before a link that cannot be read is unknown.
        var known = loaded
            .Where(entry => entry.Facts is not null)
            .ToDictionary(entry => entry.Number, entry => entry.Facts!);
        var chain = new HashSet<long>();
        for (var next = active.Number; next is { } number && chain.Add(number); )
        {
            next = known.TryGetValue(number, out var facts) ? facts.Parent : null;
        }

        // Not on the chain: below its end nobody knows. Above its end it was never active, with one exception: a root
        // above the end, and everything stored on top of it. A lost pointer can hide that such a root was active, so for these
        // the answer is unknown and not "never".
        var floor = chain.Count == 0 ? long.MaxValue : chain.Min();
        var hidden = new Dictionary<long, bool>();
        bool Hidden(long number)
        {
            var path = new List<long>();
            bool? answer = null;
            for (var next = (long?)number; answer is null; )
            {
                if (next is not { } current || !known.TryGetValue(current, out var facts) || chain.Contains(current))
                {
                    answer = false; // on the chain, or a link that cannot be read: nothing hides it
                }
                else if (hidden.TryGetValue(current, out var seen))
                {
                    answer = seen;
                }
                else if (path.Contains(current))
                {
                    answer = false; // a circle of parents, which only a changed file makes
                }
                else if (facts.Parent is null)
                {
                    answer = true; // a root above the end of the chain
                }
                else
                {
                    path.Add(current);
                    next = facts.Parent;
                }
            }

            foreach (var member in path)
            {
                hidden[member] = answer.Value;
            }

            return answer.Value;
        }

        return
        [
            .. loaded.Select(entry => new RevisionEntry(
                entry.Number,
                entry.Facts,
                entry.Error,
                active.IsDamaged ? null
                    : chain.Contains(entry.Number) ? true
                    : chain.Count == 0 ? false
                    : entry.Number < floor ? null
                    : known.ContainsKey(entry.Number) && Hidden(entry.Number) ? null
                    : false
            )),
        ];
    }

    /// <summary>
    /// Takes the lock and creates the folders. Never waits. The lock is a file lock, which the kernel releases when the
    /// process dies, so a lock that a dead process left cannot block for ever. The file stays empty and is never deleted.
    /// </summary>
    public WriterResult TryOpenWriter()
    {
        RevisionFiles.CreateFolder(_root);
        var path = Path(RevisionFiles.Lock);
        var held = OpenLock(path);
        if (held is null)
        {
            return new WriterResult(
                null,
                new RevisionError(
                    RevisionProblem.Locked,
                    $"A running server holds the lock of this directory, so only it can change the revisions. Send the change to that server. Do not delete the file '{RevisionFiles.Lock}': the lock goes with the process, not with the file."
                )
            );
        }

        try
        {
            // .NET hides every failed lock except "already locked". If a second open of the same file works, the
            // lock did nothing here (a network folder, or locking switched off) and two processes could write at once.
            if (OpenLock(path) is { } second)
            {
                second.Dispose();
                held.Dispose();
                return new WriterResult(
                    null,
                    new RevisionError(
                        RevisionProblem.LocksUnavailable,
                        "File locks do nothing in this directory, so two processes could change it at once. Writing is refused. Use a local folder or a volume, and remove DOTNET_SYSTEM_IO_DISABLEFILELOCKING."
                    )
                );
            }

            RevisionFiles.CreateFolder(Path(RevisionFiles.Folder));
            return new WriterResult(new RevisionWriter(this, held), null);
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    /// <summary>
    /// One more than every number that any entry of the folder has, also leftovers and folders, and than <c>active</c>.
    /// </summary>
    internal long NextNumber(ActiveRevision active)
    {
        var highest = active.Number ?? 0;
        foreach (var name in Names(RevisionFiles.Folder))
        {
            highest = Math.Max(highest, RevisionFiles.NumberOfAnyFile(name) ?? 0);
        }

        return highest < long.MaxValue
            ? highest + 1
            : throw new IOException(
                $"The revision numbers are used up: '{RevisionFiles.Folder}' has the number {highest}."
            );
    }

    /// <summary>
    /// True if a revision with a number above <paramref name="floor"/> has a parent or cannot be read. Then something
    /// was active after <paramref name="floor"/>, or may have been, and a root below it must not take its place.
    /// </summary>
    internal bool HasParentOrIsUnreadableAbove(long floor) =>
        FactsFiles()
            .Where(number => number > floor)
            .Any(number =>
            {
                try
                {
                    var file = RevisionFiles.ReadLimited(Path(RevisionFiles.Json(number)), RevisionFiles.MaxFactsBytes);
                    return file.Bytes is not { } bytes
                        || RevisionFiles.ReadFacts(bytes, number).Facts is not { Parent: null };
                }
                catch (UnauthorizedAccessException)
                {
                    return true;
                }
            });

    private (RevisionFacts? Facts, string? Text, RevisionError? Error) Load(long number, bool keepText)
    {
        var json = RevisionFiles.Json(number);
        var yaml = RevisionFiles.Yaml(number);
        RevisionError Damaged(string reason) => new(RevisionProblem.Damaged, reason);
        if (number < 1)
        {
            return (null, null, new RevisionError(RevisionProblem.NotFound, $"There is no revision {number}."));
        }

        var facts = RevisionFiles.ReadLimited(Path(json), RevisionFiles.MaxFactsBytes);
        switch (facts.State)
        {
            case FileState.Missing:
                // The revision that active names is not "not found": it is lost, and that must not look harmless.
                return (
                    null,
                    null,
                    ReadActive().Number == number
                        ? Damaged(
                            $"Revision {number} is the active one, but {json} is missing. Store a revision on top of revision {number}, then activate it."
                        )
                        : new RevisionError(
                            RevisionProblem.NotFound,
                            $"There is no revision {number}: {json} is missing."
                        )
                );
            case FileState.TooLarge:
                return (null, null, Damaged($"{json} is larger than 64 KiB."));
            case FileState.Unusable:
                return (null, null, Damaged($"{json} cannot be used: it is empty, a folder or a broken link."));
        }

        var (parsed, error) = RevisionFiles.ReadFacts(facts.Bytes!, number);
        if (parsed is null)
        {
            return (null, null, error);
        }

        var document = RevisionFiles.ReadLimited(Path(yaml), RevisionFiles.MaxDocumentBytes);
        if (document.Bytes is not { } bytes)
        {
            return (
                null,
                null,
                Damaged(
                    document.State switch
                    {
                        FileState.Missing => $"{yaml} is missing, but {json} exists.",
                        FileState.TooLarge => $"{yaml} is larger than 16 MiB.",
                        _ => $"{yaml} cannot be used: it is empty, a folder or a broken link.",
                    }
                )
            );
        }

        // The hash protects the document. The facts have none: damage there shows as a field that does not fit.
        if (RevisionFiles.Hash(bytes) != parsed.Sha256)
        {
            return (
                null,
                null,
                Damaged($"{yaml} does not match the hash in {json}. The document was changed after it was stored.")
            );
        }

        try
        {
            // Without the text the bytes are only checked, so that a list does not make a string of every document.
            return (parsed, keepText ? RevisionFiles.Utf8.GetString(bytes) : Valid(bytes), null);
        }
        catch (ArgumentException)
        {
            return (null, null, Damaged($"{yaml} is not valid UTF-8 text."));
        }
    }

    /// <summary>Throws for text that is not UTF-8. Gives null, so that it can stand where a text would.</summary>
    private static string? Valid(byte[] bytes)
    {
        _ = RevisionFiles.Utf8.GetCharCount(bytes);
        return null;
    }

    /// <summary>A folder in its place, a file that is too large, and anything that is not a number are damage.</summary>
    private static ActiveRevision FromFile(FileContent file) =>
        file.Bytes is { } bytes && ParseNumber(bytes) is { } number
            ? new ActiveRevision(number, false)
            : new ActiveRevision(null, true);

    /// <summary>A number, one line: digits and one line end. Anything else, also a zero, is damage.</summary>
    private static long? ParseNumber(byte[] bytes)
    {
        var text = bytes.AsSpan();
        text = text.EndsWith("\n"u8) ? text[..^1] : text;
        return
            text.Length > 0
            && text.IndexOfAnyExceptInRange((byte)'0', (byte)'9') < 0
            && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number > 0
            ? number
            : null;
    }

    private IEnumerable<long> FactsFiles() =>
        Names(RevisionFiles.Folder).Select(RevisionFiles.NumberOfFactsFile).OfType<long>();

    private IEnumerable<string> Names(string folder)
    {
        try
        {
            return Directory
                .EnumerateFileSystemEntries(Path(folder))
                .Select(System.IO.Path.GetFileName)
                .OfType<string>()
                .ToList();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    /// <summary>The lock file, or null if another holder has it. Mode 0600, like every other file.</summary>
    private static FileStream? OpenLock(string path)
    {
        try
        {
            return new FileStream(
                path,
                RevisionFiles.Options(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
            );
        }
        catch (IOException exception) when (IsLockConflict(exception))
        {
            return null;
        }
    }

    /// <summary>
    /// Only "somebody else holds it" means locked. Other failures, like a full disk, are thrown. Unix gives the error
    /// number as the HResult (EWOULDBLOCK is 11 on Linux and 35 on macOS), Windows gives 0x8007 and 32 or 33.
    /// </summary>
    private static bool IsLockConflict(IOException exception) =>
        exception.HResult is 11 or 35
        || (exception.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000)
            && (exception.HResult & 0xFFFF) is 32 or 33;
}
