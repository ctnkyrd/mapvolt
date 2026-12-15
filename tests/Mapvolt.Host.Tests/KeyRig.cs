using System.Security.Cryptography;
using System.Text;
using Mapvolt.Config.Tests;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

/// <summary>A key and its hash, made here with the base library alone, not with the code under test.</summary>
internal sealed record TestKey(string Key, string Hash)
{
    public static TestKey Make(Random random)
    {
        while (true)
        {
            var bytes = new byte[32];
            random.NextBytes(bytes);
            var key = AccessKey.Prefix + Convert.ToBase64String(bytes).TrimEnd('=');
            // Only letters and digits, which every Base64 alphabet shares.
            if (key[AccessKey.Prefix.Length..].All(char.IsAsciiLetterOrDigit))
            {
                return new(key, Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(key))));
            }
        }
    }

    public string Id => Hash[..12];

    /// <summary>A line of format 1. <paramref name="more"/> is added before the closing brace.</summary>
    public string Line(string client = "planning", string more = "") =>
        $$"""{"id":"{{Id}}","client":"{{client}}","sha256":"{{Hash}}","created":"2026-12-14"{{more}}}""";
}

/// <summary>Reads that the test gives one by one. With none left, the last one is read again: the file stays as it is.</summary>
internal sealed class ScriptedFiles : IKeyFileSystem
{
    private readonly Queue<KeyFileRead> _next = new();
    private KeyFileRead _last = KeyFileRead.Failed(KeyFileFault.Missing);

    public string? Mounts { get; set; }

    public string? Target { get; set; }

    /// <summary>When set, a read waits here until the test lets it go: a read that hangs.</summary>
    public SemaphoreSlim? Gate { get; set; }

    private int _hanging;

    /// <summary>How many reads wait at the gate now.</summary>
    public int Hanging => Volatile.Read(ref _hanging);

    /// <summary>The reads that wait go on, and later ones do not wait.</summary>
    public void Open()
    {
        var gate = Gate;
        Gate = null;
        gate?.Release(int.MaxValue / 2);
    }

    public static KeyFileRead Text(string content) => KeyFileRead.Of(Encoding.UTF8.GetBytes(content));

    public void Then(KeyFileRead read)
    {
        lock (_next)
        {
            _next.Enqueue(read);
        }
    }

    public KeyFileRead Read(string path)
    {
        if (Gate is { } gate)
        {
            Interlocked.Increment(ref _hanging);
            gate.Wait();
            Interlocked.Decrement(ref _hanging);
        }
        lock (_next)
        {
            _last = _next.TryDequeue(out var read) ? read : _last;
            return _last;
        }
    }

    public string? MountInfo() => Mounts;

    public string? LinkTarget(string path) => Target;
}

internal sealed class Logs : ILogger
{
    private readonly List<(LogLevel Level, string Text)> _lines = [];

    public (LogLevel Level, string Text)[] Lines
    {
        get
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    )
    {
        lock (_lines)
        {
            _lines.Add((logLevel, formatter(state, exception)));
        }
    }
}

/// <summary>The file of keys with scripted reads and a clock that stands at noon of 20 December 2026.</summary>
internal sealed class KeyRig : IDisposable
{
    public const string Path = "/etc/mapvolt/keys";
    public const string Format = "{\"format\":1}\n";

    /// <param name="make">Builds the file of keys from this rig, for a test that needs another constructor.</param>
    public KeyRig(Func<KeyRig, KeyFile>? make = null)
    {
        Clock.Advance(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero) - DateTimeOffset.UnixEpoch);
        File = make?.Invoke(this) ?? new KeyFile(Path, Files, Clock, Logs);
    }

    public ManualClock Clock { get; } = new();
    public ScriptedFiles Files { get; } = new();
    public Logs Logs { get; } = new();
    public KeyFile File { get; }

    /// <summary>The format line and the given lines, each with its newline.</summary>
    public static string Content(params string[] lines) => Format + string.Concat(lines.Select(l => l + "\n"));

    /// <summary>One check per read, at the time each check asks for. Returns the waits that the checks asked for.</summary>
    public TimeSpan[] Reads(params KeyFileRead[] reads)
    {
        var waits = new TimeSpan[reads.Length];
        for (var i = 0; i < reads.Length; i++)
        {
            Files.Then(reads[i]);
            waits[i] = File.Check();
            Clock.Advance(waits[i]);
        }
        return waits;
    }

    public TimeSpan[] Reads(params string[] contents) => Reads([.. contents.Select(ScriptedFiles.Text)]);

    /// <summary>Two equal reads: the content applies.</summary>
    public void Applies(string content) => Reads(content, content);

    /// <summary>
    /// The content applies as the fifth of five reads that differ, so nothing enters the memory of revoked hashes and
    /// the rules per line are seen alone.
    /// </summary>
    public void AppliesOnce(string content) =>
        Reads([.. Enumerable.Range(1, 4).Select(i => Format + $"{{\"format\":{i}}}\n"), content]);

    public void Dispose() => File.Dispose();
}
