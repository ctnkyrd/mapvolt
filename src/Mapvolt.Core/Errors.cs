namespace Mapvolt.Core;

// errors: every text in here may be shown to a client
public enum ErrorKind
{
    MissingParameter,
    InvalidParameter,
    UnknownLayer,
    UnknownStyle,
    UnknownCrs,
    UnknownFormat,
    UnsupportedOperation,
    LimitReached,
    Busy,
    SourceUnavailable,
    Unauthenticated, // no key, and nothing or not this name is public (also if it does not exist); or not a valid key
    Forbidden, // a valid key, but the active document does not name its client; a hidden layer is UnknownLayer
}

/// <summary>An error whose message may be shown to a client. Never put secrets or driver text in it.</summary>
public sealed class MapvoltException(ErrorKind kind, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public ErrorKind Kind { get; } = kind;

    /// <summary>
    /// Set by a source when the table of this layer no longer fits the facts that the query carried. The kind stays as it
    /// is. The host inspects the layer again. Null for every other error.
    /// </summary>
    public string? StaleLayer { get; init; }
}
