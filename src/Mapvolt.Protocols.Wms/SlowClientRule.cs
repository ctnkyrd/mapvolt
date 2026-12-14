namespace Mapvolt.Protocols.Wms;

/// <summary>
/// When a client that takes its answer too slowly is disconnected. An answer holds memory until it is sent, so
/// without this rule a few clients that read a byte a second keep the memory that the maps of others need.
/// </summary>
/// <param name="BytesPerSecond">The least a client takes on average, over the whole answer.</param>
/// <param name="Grace">Time that every answer gets on top.</param>
/// <param name="Standstill">
/// The longest time in which the system takes nothing more for the client, also for one that was fast before. It must
/// be longer than a client at the least rate needs for one step of the buffers on the way; see PacedWriter.
/// </param>
public sealed record SlowClientRule(int BytesPerSecond, TimeSpan Grace, TimeSpan Standstill)
{
    public static SlowClientRule Default { get; } = new(8_000, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));
}
