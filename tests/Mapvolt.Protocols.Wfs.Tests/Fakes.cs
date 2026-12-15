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
                owner._lines.Add((category, logLevel, $"{formatter(state, exception)} {exception}"));
            }
        }
    }
}
