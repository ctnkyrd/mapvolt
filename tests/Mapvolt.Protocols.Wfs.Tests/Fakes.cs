using Mapvolt.Core;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Protocols.Wfs.Tests;

internal sealed class FakeSnapshots : ISnapshotProvider
{
    private Snapshot? _current = Samples.Full();

    /// <summary>Runs after each read, so that a test can change the snapshot under a request.</summary>
    public Action? AfterRead { get; set; }

    public Snapshot? Current
    {
        get
        {
            var current = _current;
            AfterRead?.Invoke();
            return current;
        }
        set => _current = value;
    }
}

/// <summary>Keeps what the server logs, with the text of the exceptions.</summary>
internal sealed class LogLines : ILoggerProvider
{
    private readonly List<(string Category, LogLevel Level, string Text)> _lines = [];
    private readonly List<LogEntry> _entries = [];

    public (string Category, LogLevel Level, string Text)[] Lines
    {
        get
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }
    }

    /// <summary>Each line with the named values of its message, in the order they came.</summary>
    public LogEntry[] Entries
    {
        get
        {
            lock (_lines)
            {
                return [.. _entries];
            }
        }
    }

    /// <summary>Only what the product writes. ASP.NET writes the address of each request itself.</summary>
    public IEnumerable<(LogLevel Level, string Text)> OfMapvolt =>
        Lines
            .Where(line => line.Category.StartsWith("Mapvolt", StringComparison.Ordinal))
            .Select(line => (line.Level, line.Text));

    public void Clear()
    {
        lock (_lines)
        {
            _lines.Clear();
            _lines.TrimExcess();
            _entries.Clear();
        }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose() { }

    private sealed class Logger(LogLines owner, string category) : ILogger
    {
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
            lock (owner._lines)
            {
                var text = $"{formatter(state, exception)} {exception}";
                owner._lines.Add((category, logLevel, text));
                KeyValuePair<string, object?>[] fields = state is IEnumerable<KeyValuePair<string, object?>> pairs
                    ? [.. pairs]
                    : [];
                owner._entries.Add(new LogEntry(category, logLevel, text, fields));
            }
        }
    }
}

/// <summary>A line of the log and the named values of its message, such as {Layer}.</summary>
internal sealed record LogEntry(
    string Category,
    LogLevel Level,
    string Text,
    IReadOnlyList<KeyValuePair<string, object?>> Fields
)
{
    /// <summary>The value of a name, whatever its case, as text. Null: the message has no such name.</summary>
    public string? Field(string name) =>
        Fields
            .Where(field => string.Equals(field.Key, name, StringComparison.OrdinalIgnoreCase))
            .Select(field => Convert.ToString(field.Value, System.Globalization.CultureInfo.InvariantCulture))
            .FirstOrDefault();
}
