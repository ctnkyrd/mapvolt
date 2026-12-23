namespace Mapvolt.Config;

/// <summary>
/// Holds the lock of a directory until it is disposed. Its calls run one after the other. The host owns the writer
/// for the life of the process. There is no cancellation inside <see cref="Store"/> and <see cref="Activate"/>: a
/// kill at any moment must be safe anyway, and a half finished call leaves nothing that a reader can mistake.
/// </summary>
public sealed class RevisionWriter : IDisposable
{
    private readonly RevisionStore _store;
    private readonly FileStream _lock;
    private readonly Lock _gate = new();
    private bool _disposed;

    internal RevisionWriter(RevisionStore store, FileStream held)
    {
        _store = store;
        _lock = held;
    }

    /// <summary>
    /// Stores a new revision if <paramref name="expected"/> is still what is active. The order of the file operations
    /// is the contract: whatever moment a kill comes, a reader finds the old active revision, and a revision either
    /// does not exist or is whole. <paramref name="author"/> that is too long or has control characters is an
    /// <see cref="ArgumentException"/> and nothing is stored. A disk error is thrown, and <c>active</c> stays.
    /// </summary>
    public StoreResult Store(
        ConfigurationDocument document,
        ActiveRevision expected,
        string? author,
        long? contentOf = null
    )
    {
        ArgumentNullException.ThrowIfNull(document);
        RevisionFiles.CheckAuthor(author);
        ArgumentOutOfRangeException.ThrowIfLessThan(contentOf ?? 1, 1L, nameof(contentOf));
        var content = RevisionFiles.Utf8.GetBytes(document.Text);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // 1. Under the lock, so nobody else can move it now. This is the check of the operator's base.
            var active = _store.ReadActive();
            if (active != expected)
            {
                return new StoreResult(null, BaseMoved($"The change was made against {Describe(expected)}", active));
            }

            var number = _store.NextNumber(active);
            var facts = new RevisionFacts(
                number,
                RevisionFiles.ToSecond(_store.Now),
                author,
                active.Number,
                contentOf,
                RevisionFiles.Hash(content)
            );
            var yaml = _store.Path(RevisionFiles.Yaml(number));
            var json = _store.Path(RevisionFiles.Json(number));
            var temporary = json + ".tmp";

            // 2 and 3. The document first, then the facts under a temporary name. Both are created with CreateNew, so a
            // second writer that the lock did not stop (a host and a container on one shared folder) fails here and
            // cannot overwrite anything. Each is flushed before it is closed. A kill leaves a file that no reader looks
            // at, and its number is not used again. After an error both are deleted, so that a full disk does not get
            // fuller with every try. The next revision may then take the number, which nobody was told.
            RevisionFiles.WriteFlushed(yaml, content, _store.FirstFlush);
            // Only around this write. Before it the document may be a file of somebody else, and from the next step on an
            // error can come although the revision exists.
            try
            {
                RevisionFiles.WriteFlushed(temporary, RevisionFiles.WriteFacts(facts), _store.FirstFlush);
            }
            catch
            {
                RevisionFiles.Discard(yaml);
                throw;
            }

            // 4. The rename is the moment the revision exists. A reader lists revisions by the name 000042.json.
            if (File.Exists(json))
            {
                throw new IOException(
                    $"{RevisionFiles.Json(number)} appeared while it was being stored. Nothing was replaced."
                );
            }

            File.Move(temporary, json, overwrite: false);

            // 5. A directory cannot be flushed from .NET. Flushing the renamed file once more is the nearest thing, and
            // it usually writes the rename too. If it fails, the revision is there but not known to be on the disk, so
            // the error is thrown and the caller does not activate it.
            _store.SecondFlush(json);
            return new StoreResult(facts, null);
        }
    }

    /// <summary>Makes a stored revision the active one. Refused unless its parent is still active.</summary>
    public ActivateResult Activate(long number)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // 1. The revision is read and verified, and its parent is compared with what is active now. The parent is
            // the base, so the caller names none, and the chain of parents is the list of what was ever active.
            var (revision, error) = _store.Read(number);
            if (revision is null)
            {
                return new ActivateResult(error, null);
            }

            var active = _store.ReadActive();
            var parent = revision.Facts.Parent;
            if (active.Number == number)
            {
                return new ActivateResult(
                    new RevisionError(
                        RevisionProblem.BaseMoved,
                        $"Revision {number} is already active. Nothing was changed."
                    ),
                    null
                );
            }

            if (parent != active.Number)
            {
                return new ActivateResult(
                    BaseMoved(
                        $"Revision {number} was stored on top of {Describe(new ActiveRevision(parent, false))}",
                        active
                    ),
                    null
                );
            }

            // A revision without a parent is the first one, or a repair. After a lost pointer it must not be an old first
            // revision: a later revision with a parent was active once, and going back by this way would hide that.
            if (parent is null && _store.HasParentOrIsUnreadableAbove(number))
            {
                return new ActivateResult(
                    new RevisionError(
                        RevisionProblem.BaseMoved,
                        $"Revision {number} has no parent, but later revisions were stored on top of others and may have been active. Nothing was changed. Store its content as a new revision instead."
                    ),
                    null
                );
            }

            // 2. The new pointer under a temporary name, flushed before it is closed. A kill leaves the old pointer. The
            // name has the number, so a leftover of this exact name is of a killed attempt for the same revision. It is
            // removed first, and the file is made with CreateNew: no link that somebody put there is followed, and no old
            // mode stays. Besides this the store deletes only what a write could not finish.
            var temporary = _store.Path($"active.{RevisionFiles.Name(number)}.tmp");
            var path = _store.Path(RevisionFiles.Active);
            File.Delete(temporary);
            RevisionFiles.WriteFlushed(
                temporary,
                System.Text.Encoding.ASCII.GetBytes($"{number}\n"),
                _store.FirstFlush
            );

            // 3. The switch. One rename in one folder replaces the old file, so a reader has the old or the new one.
            File.Move(temporary, path, overwrite: true);

            // 4. The second flush. The switch has happened, so a failure here is a warning and not an exception.
            string? warning = null;
            try
            {
                _store.SecondFlush(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                warning =
                    $"Revision {number} is active, but writing the file '{RevisionFiles.Active}' to the disk failed ({exception.GetType().Name}). After a power cut the old revision may be active again.";
            }

            // 5. If another writer got past a lock that does not work, it can have replaced the pointer in between, and
            // then this read sees its number. That is often so, but not always: when both write at the same moment, both
            // can be told "active" (13 of 400 rounds on macOS, 85 of 400 on Linux, measured). So two writers without a
            // working lock are sometimes noticed, never prevented. The answer is to run commands in the container.
            var now = _store.ReadActive();
            return now == new ActiveRevision(number, false)
                ? new ActivateResult(null, warning)
                : new ActivateResult(
                    new RevisionError(
                        RevisionProblem.BaseMoved,
                        $"Revision {number} was made active, but now {Describe(now)} is. Another process wrote at the same time, so the lock does not work here. Check what is active before you go on."
                    ),
                    null
                );
        }
    }

    /// <summary>Gives the lock back. The lock file stays. Calling it twice is fine.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                _lock.Dispose();
            }
        }
    }

    private static string Describe(ActiveRevision revision) =>
        revision switch
        {
            { IsDamaged: true } => $"a damaged '{RevisionFiles.Active}' file",
            { Number: { } number } => $"revision {number}",
            _ => "no active revision",
        };

    /// <summary>Says what was meant and what is active now, with the next step. No author, no absolute path.</summary>
    private RevisionError BaseMoved(string meant, ActiveRevision now) =>
        new(
            RevisionProblem.BaseMoved,
            now.IsDamaged
                ? $"{meant}, but the file '{RevisionFiles.Active}' is damaged. Nothing was changed. {(Directory.Exists(_store.Path(RevisionFiles.Active)) ? $"'{RevisionFiles.Active}' is a folder: remove it first. Then repair" : "Repair it")}: store the document on the damaged state, then activate that revision."
                : $"{meant}, but now {(now.Number is { } number ? $"revision {number} is active" : "no revision is active")}. Nothing was changed. Run plan again against what is active now."
        );
}
