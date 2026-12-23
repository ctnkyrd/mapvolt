using System.Collections.Immutable;
using Mapvolt.Config;

namespace Mapvolt.Host;

/// <summary>How a <c>plan</c>, an <c>apply</c> or a <c>rollback</c> ended. The client has the sentence for each.</summary>
internal enum ChangeOutcome
{
    Valid,
    Same,
    Active,
    Invalid,
    NoBase,
    StaleBase,
    UnknownBase,
    BaseWithoutActive,
    Running,
    NotSettled,
    TooSlow,
    Starting,
    Stopping,
    PointerDamaged,
    PointerIsFolder,
    ActiveUnreadable,
    StoreUnreadable,
    NotFound,
    RevisionUnreadable,
    HoldsPassword,
    ActiveMoved,
    NotStored,
    NotActivated,
    TwoWriters,
    NotSwitched,
    NeedsRestart,
}

/// <param name="Line">0: it has no place in the document.</param>
internal sealed record ErrorLine(int Line, int Column, string Message)
{
    public static ErrorLine Of(ConfigurationError error) => new(error.Line, error.Column, error.Message);
}

/// <summary>A line of a stored revision that holds the password of a source.</summary>
internal sealed record HeldPassword(int Line, string Source)
{
    /// <summary>An answer names no more of them, and the client says so when it gets this many.</summary>
    public const int Most = 100;
}

/// <param name="ComparedWith">The revision that the server serves. Null: none.</param>
/// <param name="Revision">The revision that <c>active</c> names, if it is another one or cannot be read; the new one after a change.</param>
/// <param name="Reason">Why, where <paramref name="Outcome"/> does not say it and no line of the document is at fault.</param>
internal sealed record ChangeAnswer(
    ChangeOutcome Outcome,
    long? ComparedWith = null,
    long? Revision = null,
    long? Replaced = null,
    long? ContentOf = null,
    string? Changes = null,
    string? Losses = null,
    string? Reason = null,
    string? SinceBase = null,
    bool FlushFailed = false
)
{
    public ImmutableArray<ErrorLine> Errors { get; init; } = [];

    public ImmutableArray<ErrorLine> Warnings { get; init; } = [];

    /// <summary>
    /// The sources that are silent, or the one whose password it is. Never cleaned: a source may have the name of its
    /// database.
    /// </summary>
    public ImmutableArray<string> Sources { get; init; } = [];

    /// <summary>
    /// Only with <see cref="ChangeOutcome.Same"/>: the sources whose connection has another text than the one that the
    /// server uses. Never cleaned.
    /// </summary>
    public ImmutableArray<string> NewConnections { get; init; } = [];

    /// <summary>Only with <see cref="ChangeOutcome.Active"/>: how many layers cannot be drawn now.</summary>
    public int LayersOff { get; init; }

    /// <summary>
    /// Only with <see cref="ChangeOutcome.TwoWriters"/>: the revision that is active now. Null: it is not known, or no start
    /// could serve it, so a restart would take all layers away.
    /// </summary>
    public long? ActiveNow { get; init; }

    /// <summary>
    /// Only with <see cref="ChangeOutcome.Active"/> after a <c>rollback</c>: the first 100 lines of <see cref="ContentOf"/>
    /// with a password. The names of the sources are never cleaned.
    /// </summary>
    public ImmutableArray<HeldPassword> HeldPasswords { get; init; } = [];
}
