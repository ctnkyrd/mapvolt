using System.Text.Json;

namespace Mapvolt.Host;

/// <summary>What the server says to one command: a status of HTTP, and JSON or a document.</summary>
internal sealed record AdminAnswer(int Code, byte[] Body, string Type = "application/json")
{
    public static AdminAnswer Json(int code, object value) => new(code, JsonSerializer.SerializeToUtf8Bytes(value));

    public static AdminAnswer Error(int code, string error) => Json(code, new { error });
}

/// <summary>
/// The answers of the commands. They are about the configuration that is active when they are asked, which after a
/// switch is not the one that the server started with.
/// </summary>
/// <param name="active">The active configuration of the moment, asked once for each answer.</param>
internal sealed class AdminAnswers(Func<LiveConfiguration> active)
{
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
}
