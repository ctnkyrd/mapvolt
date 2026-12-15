using System.Diagnostics.CodeAnalysis;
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

    /// <summary>
    /// The same read into a buffer that the caller keeps from check to check, so that a check of a file that did not
    /// change allocates nothing large. The buffer grows as needed, never beyond <see cref="KeyFile.LargestBytes"/> and
    /// one byte more. The content is the first <paramref name="length"/> bytes. The default reads whole and replaces
    /// the buffer.
    /// </summary>
    KeyFileFault ReadInto(string path, ref byte[] buffer, out int length)
    {
        var read = Read(path);
        buffer = read.Content ?? [];
        length = buffer.Length;
        return read.Fault;
    }

    /// <summary>The text of <c>/proc/self/mountinfo</c>, or null where there is none.</summary>
    string? MountInfo();

    /// <summary>The full path that a link finally points to, or null if the path is no link.</summary>
    string? LinkTarget(string path);
}

/// <summary>
/// The file <c>keys</c>, format 1. A thread of its own checks it by content: 1 s after the last check, and 100 ms
/// after a read that gave a new result, which applies only when the second read is equal. Lookups never wait for a read.
/// </summary>
internal sealed partial class KeyFile : IDisposable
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

    private readonly string _path;
    private readonly IKeyFileSystem _files;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<KeyLines, long, HashSet<string>, KeyJudgement?, KeyJudgement> _judge;

    // What the other threads read. Each is written as a whole.
    private KeyJudgement? _state;
    private string? _problem;
    private long _lastEnded;

    // What a check keeps. Only the thread of checks, or a test that calls Check, touches these.
    private readonly HashSet<string> _revoked = new(StringComparer.Ordinal);
    private byte[] _buffer = [];
    private Applied? _applied;
    private KeyFileRead? _pending;
    private int _differing;
    private int _equalToApplied; // reads in a row that equal the applied content
    private KeyJudgement? _judged; // the last judgement from lines, also while a fault takes all keys
    private string? _loggedSummary;
    private string? _loggedProblem;

    private Thread? _thread;
    private int _started;
    private int _disposed;

    /// <param name="judge">How the lines are judged; null for <see cref="KeyJudgement.Of"/>. A test plants a fault here.</param>
    public KeyFile(
        string path,
        IKeyFileSystem files,
        TimeProvider clock,
        ILogger logger,
        Func<KeyLines, long, HashSet<string>, KeyJudgement?, KeyJudgement>? judge = null
    )
    {
        _judge = judge ?? KeyJudgement.Of;
        _path = path;
        _files = files;
        _clock = clock;
        _logger = logger;
        _lastEnded = clock.GetTimestamp();
    }

    /// <summary>Completes when the first result applies, also one where no key is valid.</summary>
    public Task FirstResult => _first.Task;

    /// <summary>The clock of the file, which the warnings about keys in addresses also use.</summary>
    public TimeProvider Clock => _clock;

    /// <summary>The state that applies now. It is a new object each time a state is published.</summary>
    public KeyJudgement? State => Volatile.Read(ref _state);

    /// <summary>Why the state is degraded, or null.</summary>
    public string? Problem =>
        IsStale
            ? $"No check of the file {_path} has ended for {StaleAfter.TotalSeconds:0} s."
            : Volatile.Read(ref _problem);

    /// <summary>Time is read from the clock at each lookup: the thread of checks may be what hangs.</summary>
    private bool IsStale => _clock.GetElapsedTime(Volatile.Read(ref _lastEnded)) >= StaleAfter;

    /// <summary>Starts the thread that calls <see cref="Check"/> and then waits, on the clock, for the time it returns.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "mapvolt-keys" };
            _thread.Start();
        }
    }

    private void Run()
    {
        using var wake = new ManualResetEventSlim();
        using var timer = _clock.CreateTimer(
            static woken => ((ManualResetEventSlim)woken!).Set(),
            wake,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan
        );
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var wait = Check();
                wake.Reset();
                timer.Change(wait, Timeout.InfiniteTimeSpan);
                wake.Wait(_stop.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed.
        }
    }

    /// <summary>One check: read, judge, apply. Returns the time to wait before the next one.</summary>
    public TimeSpan Check()
    {
        try
        {
            var fault = ReadFile(out var length);
            var wait = Step(fault, _buffer.AsSpan(0, length), _clock.GetUtcNow().UtcTicks);
            // Not in a finally: a check that fails ends nothing, and after 10 s no key is valid. Nor does a check
            // end while a read waits for its second: only one that has no doubt about the file.
            if (_pending is null)
            {
                Volatile.Write(ref _lastEnded, _clock.GetTimestamp());
            }
            return wait;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Failed(error);
            return CheckEvery;
        }
    }

    /// <summary>The client of a valid key, or null for a key that is not valid now. Allocates nothing.</summary>
    public string? ClientOf(ReadOnlySpan<char> key)
    {
        if (!AccessKey.HasForm(key) || Volatile.Read(ref _state) is not { } state || IsStale)
        {
            return null;
        }
        Span<char> hash = stackalloc char[AccessKey.HashLength];
        AccessKey.HashInto(key, hash);
        return state.Lookup.TryGetValue(hash, out var entry) && _clock.GetUtcNow().UtcTicks < entry.ExpiresEnd
            ? entry.Client
            : null;
    }

    /// <summary>
    /// The id and the client of a key that a line of the file holds, valid or not, or false. For the warning about a
    /// key that came in an address; never for a decision.
    /// </summary>
    public bool TryKnow(
        ReadOnlySpan<char> key,
        [NotNullWhen(true)] out string? id,
        [NotNullWhen(true)] out string? client
    )
    {
        id = client = null;
        if (!AccessKey.HasForm(key) || Volatile.Read(ref _state) is not { } state)
        {
            return false;
        }
        Span<char> hash = stackalloc char[AccessKey.HashLength];
        AccessKey.HashInto(key, hash);
        if (!state.Known.TryGetValue(hash, out client))
        {
            return false;
        }
        id = new string(hash[..KeyLines.PrefixLength]);
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }
        _stop.Cancel();
        // A read that hangs cannot be stopped; the thread does not hold the process (it is a background thread).
        if (_thread is null || _thread.Join(CheckEvery))
        {
            _stop.Dispose();
        }
    }

    private KeyFileFault ReadFile(out int length)
    {
        try
        {
            return _files.ReadInto(_path, ref _buffer, out length);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            length = 0;
            return KeyFileFault.Unreadable;
        }
    }

    /// <summary>
    /// A result applies when two reads in a row are equal, or when the fifth read in a row differs from the one
    /// before. The first of two reads that are equal is the one that differs from the applied result. A read that
    /// equals the applied content drops the waiting read only when it is the second of them in a row: a file that
    /// flips between two contents still applies the new one.
    /// </summary>
    private TimeSpan Step(KeyFileFault fault, ReadOnlySpan<byte> content, long now)
    {
        if (_applied is { } applied && Same(fault, content, applied.Read))
        {
            if (++_equalToApplied >= 2)
            {
                (_pending, _differing) = (null, 0);
            }
            if (applied.IsForced)
            {
                // The forced read and this one are two equal reads.
                var confirmed = applied with { IsForced = false };
                Publish(confirmed, now);
                Remember(confirmed.Lines);
                _applied = confirmed;
            }
            else if (_state is { } state && now >= state.NextChange)
            {
                Publish(applied, now);
            }
            return CheckEvery;
        }
        _equalToApplied = 0;
        var isSecond = _pending is not null && Same(fault, content, _pending);
        var read =
            isSecond ? _pending!
            : fault == KeyFileFault.None ? KeyFileRead.Of(content.ToArray())
            : KeyFileRead.Failed(fault);
        if (!isSecond && ++_differing < DifferentReads)
        {
            _pending = read;
            return SecondReadAfter;
        }
        // Nothing is kept before the result is published: if it fails, the old state and this read stay as they are.
        var next = new Applied(read, read.Content is null ? null : KeyLines.Parse(read.Content), !isSecond);
        Publish(next, now);
        if (isSecond)
        {
            Remember(next.Lines);
        }
        (_applied, _pending, _differing) = (next, null, 0);
        return CheckEvery;
    }

    /// <summary>Only lines that are exactly format 1 and revoked, and only from two equal reads.</summary>
    private void Remember(KeyLines? lines) =>
        _revoked.UnionWith(lines?.Good.Where(l => l.IsRevoked).Select(l => l.Hash) ?? []);

    private void Publish(Applied applied, long now)
    {
        var state = applied.Lines is null ? null : _judge(applied.Lines, now, _revoked, _judged);
        _judged = state ?? _judged;
        Volatile.Write(ref _state, state);
        var problem = state is null ? NoLine(applied.Read.Fault) : ProblemOf(state, applied.IsForced);
        Volatile.Write(ref _problem, problem);
        if ((state?.Summary) != _loggedSummary)
        {
            _loggedSummary = state?.Summary;
            if (_loggedSummary is not null)
            {
                KeysRead(_loggedSummary);
            }
        }
        if (problem != _loggedProblem)
        {
            _loggedProblem = problem;
            if (problem is not null)
            {
                Warned(problem);
            }
        }
        if (_first.Task.IsCompleted)
        {
            return;
        }
        WarnIfMountedAlone();
        _first.TrySetResult();
    }

    private string NoLine(KeyFileFault fault) =>
        fault switch
        {
            KeyFileFault.Missing => $"The file {_path} named by {Variable} does not exist. No key is valid.",
            KeyFileFault.TooLarge =>
                $"The file {_path} is larger than {LargestBytes:N0} bytes. No key is valid. Delete the lines of keys that are revoked or expired.",
            KeyFileFault.Unreadable =>
                $"The file {_path} is empty, is not a regular file, or cannot be read. No key is valid. Let the user of Mapvolt read it.",
            KeyFileFault.WritableByOthers =>
                $"The file {_path} can be written by others. No key is valid. Remove that right, for example with chmod o-w.",
            _ => $"The file {_path} has no first line {{\"format\":1}}. No key is valid.",
        };

    private string? ProblemOf(KeyJudgement state, bool isForced)
    {
        var problems = new List<string>(3);
        if (state.Damaged.Length > 0)
        {
            problems.Add(
                $"{state.Damaged.Length:N0} damaged line(s) in {_path}, at {state.DamagedNumbers}. A key on a damaged line is not valid."
            );
        }
        if (state.Waiting > 0)
        {
            problems.Add($"{state.Waiting:N0} key(s) wait until no line is damaged.");
        }
        if (isForced)
        {
            problems.Add(
                $"The file changed in {DifferentReads} reads in a row. The last read applies. Look for what writes {_path}."
            );
        }
        return problems.Count == 0 ? null : string.Join(' ', problems);
    }

    private void WarnIfMountedAlone()
    {
        try
        {
            if (KeyFileMount.IsAlone(_files.MountInfo(), _path, _files.LinkTarget(_path)))
            {
                MountedAlone();
            }
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            // A path that no system accepts: the read says so.
        }
    }

    /// <summary>Compared in place: no copy of a file that did not change.</summary>
    private static bool Same(KeyFileFault fault, ReadOnlySpan<byte> content, KeyFileRead read) =>
        read.Fault == fault
        && (read.Content is null ? fault != KeyFileFault.None : content.SequenceEqual(read.Content));

    /// <summary>What applies: the read, its lines (null where no line can be judged), and whether it was forced.</summary>
    private sealed record Applied(KeyFileRead Read, KeyLines? Lines, bool IsForced);

    [LoggerMessage(LogLevel.Information, "keys read: {Summary}")]
    private partial void KeysRead(string summary);

    [LoggerMessage(LogLevel.Warning, "keys: {Problem}")]
    private partial void Warned(string problem);

    [LoggerMessage(LogLevel.Warning, MountedAloneWarning)]
    private partial void MountedAlone();

    [LoggerMessage(LogLevel.Error, "keys: a check of the file failed. No key is valid after 10 s without a check.")]
    private partial void Failed(Exception error);
}
