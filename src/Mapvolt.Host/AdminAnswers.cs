using System.Text;
using System.Text.Json;
using Mapvolt.Config;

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
/// <param name="active">The active configuration of the moment, asked once for each answer.</param>
/// <param name="secrets">Every text that may hold words of others passes through it.</param>
internal sealed class AdminAnswers(string directory, Func<LiveConfiguration> active, Secrets secrets) : IDisposable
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
        var state = active().State;
        return AdminAnswer.Json(
            200,
            new
            {
                state = state.Status,
                revision = state.Current?.Revision,
                stored = state.Facts?.Created,
                content_of = state.Facts?.ContentOf,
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
