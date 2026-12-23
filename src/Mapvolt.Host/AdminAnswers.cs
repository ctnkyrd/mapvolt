using System.Text;
using System.Text.Json;
using Mapvolt.Config;
using Mapvolt.Core;

namespace Mapvolt.Host;

/// <summary>What the server says to one command: a status of HTTP, and JSON or a document.</summary>
internal sealed record AdminAnswer(int Code, byte[] Body, string Type = "application/json")
{
    public static AdminAnswer Json(int code, object value) => new(code, JsonSerializer.SerializeToUtf8Bytes(value));

    public static AdminAnswer Error(int code, string error, long? number = null) => Json(code, new { error, number });
}

/// <summary>
/// The answers of the commands. They are about the configuration that is active when they are asked, which after a
/// switch is not the one that the server started with.
/// </summary>
/// <param name="directory">The data directory, whose revisions <c>show</c> and <c>history</c> read.</param>
/// <param name="fault">Why the active revision could not be read when the server started.</param>
/// <param name="active">The active configuration of the moment, asked once for each answer.</param>
/// <param name="secrets">Every text that may hold words of others passes through it.</param>
internal sealed class AdminAnswers(
    string directory,
    (long? Number, string Reason, string? Pointer)? fault,
    Func<LiveConfiguration> active,
    Secrets secrets
) : IDisposable
{
    private static readonly TimeSpan WaitForRead = TimeSpan.FromSeconds(5);

    private readonly RevisionStore _store = new(directory);
    private readonly SemaphoreSlim _reading = new(1, 1); // a list reads every revision, so one at a time

    public void Dispose() => _reading.Dispose();

    public Task<AdminAnswer> HistoryAsync(CancellationToken ct) => ReadingAsync(History, ct);

    /// <param name="number">Null: the active revision.</param>
    public Task<AdminAnswer> ShowAsync(long? number, CancellationToken ct) => ReadingAsync(() => Show(number), ct);

    /// <summary>From memory alone: no query, no file and no CPU slot.</summary>
    public AdminAnswer Status()
    {
        var live = active();
        var state = live.State;
        var word = state.Status;
        if (word == "unreadable" && fault is var (number, reason, pointer))
        {
            return AdminAnswer.Json(
                200,
                new
                {
                    state = word,
                    pointer,
                    number,
                    reason = Clean(reason),
                }
            );
        }
        if (state.Current is not { } snapshot)
        {
            return AdminAnswer.Json(200, new { state = word });
        }
        var off = snapshot.Unavailable.ToDictionary(l => l.Definition.Name, l => l.Reason, StringComparer.Ordinal);
        return AdminAnswer.Json(
            200,
            new
            {
                state = word,
                revision = snapshot.Revision,
                stored = state.Facts?.Created,
                content_of = state.Facts?.ContentOf,
                keys = state.Keys?.Problem is { } problem ? Clean(problem) : null,
                sources = live.Document.Sources.Select(s =>
                {
                    var (now, since) = state.SourceNow(s.Name);
                    // Only the reference: a connection that stands in the document itself is never sent.
                    var connection = Draft.IsReference(s.Connection) ? KeyMask.Of(s.Connection) : "hidden";
                    return new
                    {
                        name = s.Name,
                        connection,
                        state = now switch
                        {
                            SourceState.Answers => "answers",
                            SourceState.InDoubt => "in_doubt",
                            SourceState.Silent => "silent",
                            _ => "failing",
                        },
                        since,
                    };
                }),
                layers = live.Document.Layers.Select(l => new
                {
                    name = l.Name,
                    open = l.RightsOf(null) switch
                    {
                        LayerRights.All => "all",
                        LayerRights.Map => "maps",
                        LayerRights.Features => "features",
                        _ => "no",
                    },
                    reason = off.TryGetValue(l.Name, out var why) ? Clean(why)
                    : state.IsRefused(l.Source) ? Clean($"Source {l.Source} cannot be read at the moment.")
                    : null,
                }),
            }
        );
    }

    private async Task<AdminAnswer> ReadingAsync(Func<AdminAnswer> read, CancellationToken ct)
    {
        if (!await _reading.WaitAsync(WaitForRead, ct).ConfigureAwait(false))
        {
            return AdminAnswer.Error(503, "another command is running");
        }
        try
        {
            return read();
        }
        catch (Exception failed) when (failed is IOException or UnauthorizedAccessException)
        {
            return AdminAnswer.Error(409, Reason(failed));
        }
        finally
        {
            _reading.Release();
        }
    }

    private AdminAnswer Show(long? asked)
    {
        var number = asked;
        if (number is null)
        {
            var pointer = _store.ReadActive();
            if (pointer.IsDamaged)
            {
                return AdminAnswer.Error(409, "'active' cannot be read.");
            }
            if (pointer.Number is not { } live)
            {
                return AdminAnswer.Error(404, "No revision is active.");
            }
            number = live;
        }
        try
        {
            var (revision, error) = _store.Read(number.Value);
            if (revision is not null)
            {
                return new AdminAnswer(200, Encoding.UTF8.GetBytes(revision.Text), "application/yaml");
            }
            return error!.Kind == RevisionProblem.NotFound
                ? AdminAnswer.Error(404, "There is no such revision.")
                : AdminAnswer.Error(409, Clean(error.Message), number);
        }
        catch (Exception failed) when (failed is IOException or UnauthorizedAccessException)
        {
            return AdminAnswer.Error(409, Reason(failed), number);
        }
    }

    private AdminAnswer History()
    {
        var pointer = _store.ReadActive();
        return AdminAnswer.Json(
            200,
            new
            {
                pointer = !pointer.IsDamaged ? null
                : Directory.Exists(Path.Combine(directory, "active")) ? "folder"
                : "damaged",
                revisions = _store
                    .List()
                    .Select(e => new
                    {
                        number = e.Number,
                        stored = e.Facts?.Created,
                        content_of = e.Facts?.ContentOf,
                        state = e.Error is not null ? "damaged"
                        : e.Number == pointer.Number ? "active"
                        : e.WasActive switch
                        {
                            true => "was active",
                            false => "never active",
                            null => "unknown",
                        },
                        note = e.Error is null ? null : Clean(e.Error.Message),
                    }),
            }
        );
    }

    private string Reason(Exception failed) =>
        failed is UnauthorizedAccessException ? "no permission" : Clean(failed.Message.TrimEnd('.'));

    private string Clean(string text) => secrets.Clean(KeyMask.Of(text));
}
