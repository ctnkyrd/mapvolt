using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>
/// The only logger of the server: one line per event, on the console. The rule, in one sentence: what can come from
/// a connection or a driver (every exception, and every message) passes through <see cref="Secrets.Clean"/> here,
/// except the one line about the open addresses (<see cref="ListeningCategory"/>), which our code writes from the
/// listen setting and which must stay readable also when the database is on the same address. An exception is written as the type and the message of each exception in the chain, without a stack
/// trace and without data, and the addresses that a driver adds to its messages (the resolved IP of a host name)
/// are masked as well.
/// </summary>
internal sealed partial class LineLoggerProvider(Secrets secrets, TextWriter output) : ILoggerProvider
{
    private readonly Lock _gate = new();

    // Deepest chain that is written. A cycle cannot happen in .NET, but a deep one can.
    private const int MaxDepth = 8;

    public ILogger CreateLogger(string categoryName) => new Line(this, categoryName);

    public void Dispose() { }

    private void Write(string line)
    {
        lock (_gate)
        {
            output.WriteLine(line);
            output.Flush();
        }
    }

    /// <summary>The line, without its end. Public for tests.</summary>
    public string Format(DateTimeOffset time, LogLevel level, string category, string message, Exception? error)
    {
        var line = new StringBuilder();
        line.Append(time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        line.Append(' ').Append(Name(level)).Append(' ').Append(Short(category)).Append(": ");
        // Only the open addresses are written as they are: the server may listen on the very address of a database
        // that is not local, and the first thing a user needs is to read where the server is.
        // Keys first: a connection value inside a key would cut the mask short and leave the rest readable.
        message = KeyMask.Of(message);
        line.Append(IsOurs(category) ? message : secrets.Clean(message));
        if (error is not null)
        {
            line.Append(" | ").Append(secrets.Clean(MaskAddresses(KeyMask.Of(Describe(error, 0)))));
        }
        return OneLine(line.ToString());
    }

    private static string Describe(Exception error, int depth)
    {
        var text = new StringBuilder($"{error.GetType().Name}: {error.Message}");
        if (depth >= MaxDepth)
        {
            return text.ToString();
        }
        if (error is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                text.Append(" <- ").Append(Describe(inner, depth + 1));
            }
        }
        else if (error.InnerException is { } cause)
        {
            text.Append(" <- ").Append(Describe(cause, depth + 1));
        }
        return text.ToString();
    }

    /// <summary>The category of the one line that is not value-filtered: the open addresses.</summary>
    public const string ListeningCategory = "Mapvolt.Host.Listening";

    private const string FrameworkCategory = "Microsoft.AspNetCore";

    private static bool IsOurs(string category) => category == ListeningCategory;

    // The loopback addresses are no secret. Every other address that a driver names stays masked.
    internal static string MaskAddresses(string text) =>
        Address()
            .Replace(text, match =>
                match.Value is "127.0.0.1" or "[::1]" or "::1"
                || match.Value.StartsWith("127.0.0.1:", StringComparison.Ordinal)
                || match.Value.StartsWith("[::1]:", StringComparison.Ordinal)
                    ? match.Value
                    : "[address]"
            );

    private static string OneLine(string text) =>
        text.Contains('\n', StringComparison.Ordinal) || text.Contains('\r', StringComparison.Ordinal)
            ? text.ReplaceLineEndings(" ")
            : text;

    private static string Name(LogLevel level) =>
        level switch
        {
            LogLevel.Trace => "trace",
            LogLevel.Debug => "debug",
            LogLevel.Information => "info ",
            LogLevel.Warning => "warn ",
            LogLevel.Error => "error",
            LogLevel.Critical => "crit ",
            _ => "     ",
        };

    private static string Short(string category) =>
        category.StartsWith("Mapvolt.", StringComparison.Ordinal) ? category["Mapvolt.".Length..] : category;

    // IPv4 with an optional port, and IPv6 in brackets or with several groups. Over-masking is better than a leak.
    [GeneratedRegex(
        @"\b\d{1,3}(\.\d{1,3}){3}(:\d{1,5})?\b|\[[0-9a-fA-F:.]+\](:\d{1,5})?|\b(?:[0-9a-fA-F]{1,4}:){3,7}[0-9a-fA-F]{1,4}\b"
    )]
    private static partial Regex Address();

    private sealed class Line(LineLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        // Below Warning the framework writes the path, the query, the request line or a header of a request. This
        // holds whatever the filters of the environment say, because a key may come in a query one day.
        public bool IsEnabled(LogLevel logLevel) =>
            logLevel != LogLevel.None
            && (logLevel >= LogLevel.Warning || !category.StartsWith(FrameworkCategory, StringComparison.Ordinal));

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }
            var message = formatter(state, exception);
            // The framework's line about the open addresses is replaced by our own (MapvoltHost.Build). It would
            // pass the value filter, and a database on this machine would hide the address.
            if (
                category == "Microsoft.Hosting.Lifetime"
                && message.StartsWith("Now listening on", StringComparison.Ordinal)
            )
            {
                return;
            }
            var text = owner.Format(DateTimeOffset.UtcNow, logLevel, category, message, exception);
            owner.Write(text);
        }
    }
}
