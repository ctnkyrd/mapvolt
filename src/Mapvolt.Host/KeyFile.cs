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

    // What the other threads read. Each is written as a whole.
    private KeyJudgement? _state;
    private string? _problem;
    private long _lastEnded;

    // What a check keeps. Only the thread of checks, or a test that calls Check, touches these.
    private readonly HashSet<string> _revoked = new(StringComparer.Ordinal);
    private KeyFileRead? _applied;
    private KeyFileRead? _pending;
    private int _differing;
    private KeyLines? _lines;
    private KeyJudgement? _judged; // the last judgement from lines, also while a fault takes all keys
    private bool _isForced;
    private string? _loggedSummary;
    private string? _loggedProblem;

    private Thread? _thread;
    private int _started;
    private int _disposed;

    public KeyFile(string path, IKeyFileSystem files, TimeProvider clock, ILogger logger)
    {
        _path = path;
        _files = files;
        _clock = clock;
        _logger = logger;
        _lastEnded = clock.GetTimestamp();
    }

    /// <summary>Completes when the first result applies, also one where no key is valid.</summary>
    public Task FirstResult => _first.Task;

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
            var wait = Step(Read(), _clock.GetUtcNow().UtcTicks);
            // Not in a finally: a check that fails ends nothing, and after 10 s no key is valid.
            Volatile.Write(ref _lastEnded, _clock.GetTimestamp());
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

    private KeyFileRead Read()
    {
        try
        {
            return _files.Read(_path);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return KeyFileRead.Failed(KeyFileFault.Unreadable);
        }
    }

    /// <summary>
    /// A result applies when two reads in a row are equal, or when the fifth read in a row differs from the one
    /// before. The first of two reads that are equal is the one that differs from the applied result.
    /// </summary>
    private TimeSpan Step(KeyFileRead read, long now)
    {
        if (_applied is not null && Same(read, _applied))
        {
            _pending = null;
            _differing = 0;
            if (_isForced)
            {
                // The forced read and this one are two equal reads.
                _isForced = false;
                Remember();
                Publish(now);
            }
            else if (_state is { } state && now >= state.NextChange)
            {
                Publish(now);
            }
            return CheckEvery;
        }
        var confirmed = _pending is not null && Same(read, _pending);
        _pending = read;
        if (!confirmed && ++_differing < DifferentReads)
        {
            return SecondReadAfter;
        }
        Apply(read, confirmed, now);
        return CheckEvery;
    }

    private void Apply(KeyFileRead read, bool confirmed, long now)
    {
        (_applied, _pending, _differing, _isForced) = (read, null, 0, !confirmed);
        _lines = read.Content is null ? null : KeyLines.Parse(read.Content);
        if (confirmed)
        {
            Remember();
        }
        Publish(now);
    }

    /// <summary>Only lines that are exactly format 1 and revoked, and only from two equal reads.</summary>
    private void Remember() => _revoked.UnionWith(_lines?.Good.Where(l => l.IsRevoked).Select(l => l.Hash) ?? []);

    private void Publish(long now)
    {
        var state = _lines is null ? null : _judged = KeyJudgement.Of(_lines, now, _revoked, _judged);
        Volatile.Write(ref _state, state);
        var problem = state is null ? NoLine() : ProblemOf(state);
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

    private string NoLine() =>
        _applied?.Fault switch
        {
            KeyFileFault.Missing => $"The file {_path} named by {Variable} does not exist. No key is valid.",
            KeyFileFault.TooLarge =>
                $"The file {_path} is larger than {LargestBytes:N0} bytes. No key is valid. Delete the lines of keys that are revoked or expired.",
            KeyFileFault.Unreadable =>
                $"The file {_path} cannot be read. No key is valid. Let the user of Mapvolt read it.",
            KeyFileFault.WritableByOthers =>
                $"The file {_path} can be written by others. No key is valid. Remove that right, for example with chmod o-w.",
            _ => $"The file {_path} has no first line {{\"format\":1}}. No key is valid.",
        };

    private string? ProblemOf(KeyJudgement state)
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
        if (_isForced)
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

    private static bool Same(KeyFileRead a, KeyFileRead b) =>
        a.Fault == b.Fault
        && (
            a.Content is null ? b.Content is null : b.Content is not null && a.Content.AsSpan().SequenceEqual(b.Content)
        );

    [LoggerMessage(LogLevel.Information, "keys read: {Summary}")]
    private partial void KeysRead(string summary);

    [LoggerMessage(LogLevel.Warning, "keys: {Problem}")]
    private partial void Warned(string problem);

    [LoggerMessage(LogLevel.Warning, MountedAloneWarning)]
    private partial void MountedAlone();

    [LoggerMessage(LogLevel.Error, "keys: a check of the file failed. No key is valid after 10 s without a check.")]
    private partial void Failed(Exception error);
}
