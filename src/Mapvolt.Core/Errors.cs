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
    Unauthenticated, // a key is needed and none was sent, or the one sent is not valid
    Forbidden, // the key is valid, but its client has no right to this
}

/// <summary>An error whose message may be shown to a client. Never put secrets or driver text in it.</summary>
public sealed class MapvoltException(ErrorKind kind, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public ErrorKind Kind { get; } = kind;
}
