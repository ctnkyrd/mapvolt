using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mapvolt.Config;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mapvolt.Host;

/// <summary>
/// The only logger of the server: one line per event, on the console. The rule, in one sentence: what can come from
/// a connection or a driver (every exception, and every message) passes through <see cref="Secrets.Clean"/> here,
/// except the one line about the open addresses (<see cref="ListeningCategory"/>), which our code writes from the
/// listen setting and which must stay readable also when the database is on the same address. An argument of the type
/// <see cref="OperatorText"/> stays readable too, and the rest of its line is cleaned. An exception is written as the type and the message
/// of each exception in the chain, without a stack
/// trace and without data, and the addresses that a driver adds to its messages (the resolved IP of a host name)
/// are masked as well. A message that others wrote is cut after <see cref="MostWritten"/> characters and shows its
/// hidden signs by number. PostgreSQL's message is not written for the codes that often quote a value of a row.
/// </summary>
internal sealed partial class LineLoggerProvider(Secrets secrets, TextWriter output) : ILoggerProvider
{
    private readonly Lock _gate = new();

    // Deepest chain that is written. A cycle cannot happen in .NET, but a deep one can.
    private const int MaxDepth = 8;

    // Most errors of one AggregateException that are written.
    private const int MostInner = 8;

    // Most characters that are written of a message that others wrote.
    private const int MostWritten = 500;

    // Most characters of such a message that the masks of addresses and of the connection read. A driver message can
    // be megabytes long. Far more than is written, because a mask can make a text shorter.
    private const int MostRead = 16 * 1024;

    private const string NotShown =
        "(message not shown, because it can hold a value of a row; the PostgreSQL log has it)";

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
    public string Format(
        DateTimeOffset time,
        LogLevel level,
        string category,
        string message,
        Exception? error,
        OperatorText? kept = null
    )
    {
        var line = new StringBuilder();
        line.Append(time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        line.Append(' ').Append(Name(level)).Append(' ').Append(Short(category)).Append(": ");
        // Only the open addresses are written as they are: the server may listen on the very address of a database
        // that is not local, and the first thing a user needs is to read where the server is.
        // Keys first: a connection value inside a key would cut the mask short and leave the rest readable.
        message = KeyMask.Of(message);
        line.Append(IsOurs(category) ? message : secrets.Clean(message, kept));
        if (error is not null)
        {
            // Each message is masked before it is cut. Once more here, for the names of types and the codes.
            line.Append(" | ").Append(secrets.Clean(Describe(error, 0)));
        }
        return OneLine(line.ToString());
    }

    private string Describe(Exception error, int depth)
    {
        var text = new StringBuilder($"{error.GetType().Name}: {Message(error)}");
        if (depth >= MaxDepth)
        {
            return text.ToString();
        }
        if (error is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions.Take(MostInner))
            {
                text.Append(" <- ").Append(Describe(inner, depth + 1));
            }
            var rest = aggregate.InnerExceptions.Count - MostInner;
            if (rest > 0)
            {
                text.Append(CultureInfo.InvariantCulture, $" <- and {rest} more");
            }
        }
        else if (error.InnerException is { } cause)
        {
            text.Append(" <- ").Append(Describe(cause, depth + 1));
        }
        return text.ToString();
    }

    /// <summary>What may be shown of the message of this error, without its type and without its causes.</summary>
    internal string Message(Exception error) =>
        error switch
        {
            // Data exception, broken constraint, error raised by a function: these classes often quote a value.
            PostgresException { SqlState: ['2', '2' or '3', ..] or ['P', '0', ..] } postgres =>
                $"{postgres.SqlState} {NotShown}",
            // Its own message repeats the messages of all errors in it.
            AggregateException { InnerExceptions.Count: > 0 and var count } => string.Create(
                CultureInfo.InvariantCulture,
                $"{count} error(s)"
            ),
            // A text of ours says what to do, so nothing cuts it.
            _ when error.GetType().Namespace?.StartsWith("Mapvolt.", StringComparison.Ordinal) == true => MaskAddresses(
                KeyMask.Of(error.Message)
            ),
            _ => Foreign(error.Message),
        };

    private string Foreign(string message)
    {
        // All of it: a plain search, and no cut can then go through a key.
        message = KeyMask.Of(message);
        var end = message.Length <= MostRead ? message.Length : WholeBefore(message, MostRead);
        return Shown(secrets.Clean(MaskAddresses(message[..end])), cut: end < message.Length);
    }

    /// <summary>
    /// The last place at or before <paramref name="end"/> where a cut goes through no value of a connection and no
    /// address. So the masks find in the part before it what they would find there in the whole text.
    /// </summary>
    private int WholeBefore(string text, int end)
    {
        int before;
        do
        {
            before = end;
            while (end > 0 && (IsOfAnAddress(text[end - 1]) || char.IsHighSurrogate(text[end - 1])))
            {
                end--;
            }
            end = secrets.StartOfValueAcross(text, end);
        } while (end != before);
        return end;
    }

    // Every sign that Address() can match.
    private static bool IsOfAnAddress(char sign) => char.IsAsciiHexDigit(sign) || sign is '.' or ':' or '[' or ']';

    /// <summary>
    /// The text with a space for each line end and every other hidden sign by its number, at most
    /// <see cref="MostWritten"/> characters of it. No sign is written in part.
    /// </summary>
    private static string Shown(string text, bool cut)
    {
        var shown = new StringBuilder();
        var lines = text.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ');
        foreach (var rune in lines.EnumerateRunes())
        {
            var sign = Draft.Visible(rune.ToString());
            if (shown.Length + sign.Length > MostWritten)
            {
                cut = true;
                break;
            }
            shown.Append(sign);
        }
        return cut ? shown.Append("... (cut)").ToString() : shown.ToString();
    }

    /// <summary>The category of the one line that is not value-filtered: the open addresses.</summary>
    public const string ListeningCategory = "Mapvolt.Host.Listening";

    private const string FrameworkCategory = "Microsoft.AspNetCore";

    private static bool IsOurs(string category) => category == ListeningCategory;

    // The loopback addresses are no secret. Every other address that a driver names stays masked.
    private static string MaskAddresses(string text) =>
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
            // By its type, which only our own code can give to an argument, never by how a text looks.
            var kept = state is IReadOnlyList<KeyValuePair<string, object?>> arguments
                ? arguments.Select(a => a.Value).OfType<OperatorText>().FirstOrDefault()
                : null;
            var text = owner.Format(DateTimeOffset.UtcNow, logLevel, category, message, exception, kept);
            owner.Write(text);
        }
    }
}
