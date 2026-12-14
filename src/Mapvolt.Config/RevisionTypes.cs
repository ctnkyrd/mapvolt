namespace Mapvolt.Config;

/// <summary>What the file <c>active</c> says. <c>(null, false)</c>: nothing is active yet.</summary>
public readonly record struct ActiveRevision(long? Number, bool IsDamaged);

/// <summary>What is known about a stored revision besides its text.</summary>
/// <param name="Parent">The revision that was active when this one was stored.</param>
/// <param name="ContentOf">For a rollback: the revision the content came from.</param>
/// <param name="Sha256">Hash of the bytes of the document file.</param>
public sealed record RevisionFacts(
    long Number,
    DateTimeOffset Created,
    string? Author,
    long? Parent,
    long? ContentOf,
    string Sha256
)
{
    // The record would print the author, which is a name. A log line or a failed assertion must not carry it.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(
            System.Globalization.CultureInfo.InvariantCulture,
            $"Number = {Number}, Created = {Created:O}, Parent = {Parent}, ContentOf = {ContentOf}, Sha256 = {Sha256}"
        );
        return true;
    }
}

/// <summary>A stored revision. The caller runs <see cref="ConfigurationDocument.Parse"/> on the text.</summary>
public sealed record Revision(RevisionFacts Facts, string Text)
{
    // The text is a whole document and may hold what an operator pasted into a comment. It is never printed.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Facts = {Facts}");
        return true;
    }
}

public enum RevisionProblem
{
    NotFound,
    Damaged,
    Newer,
    BaseMoved,
    Locked,
    LocksUnavailable,
}

/// <summary>An expected refusal. The message holds relative file names only, and never an author.</summary>
public sealed record RevisionError(RevisionProblem Kind, string Message);

/// <summary>The revision, or the reason why it cannot be read. Never both.</summary>
public sealed record RevisionResult(Revision? Revision, RevisionError? Error);

/// <summary>The facts of the new revision, or the reason why nothing was stored. Never both.</summary>
public sealed record StoreResult(RevisionFacts? Stored, RevisionError? Error);

/// <summary>No error: the revision is active. A warning: it is active, but the last flush failed.</summary>
public sealed record ActivateResult(RevisionError? Error, string? Warning);

/// <summary>The writer, or the reason why there is none. Never both.</summary>
public sealed record WriterResult(RevisionWriter? Writer, RevisionError? Error);

/// <summary>One line of the history. <c>WasActive</c> is null where a damaged revision hides the answer.</summary>
public sealed record RevisionEntry(long Number, RevisionFacts? Facts, RevisionError? Error, bool? WasActive);
