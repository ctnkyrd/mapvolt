namespace Mapvolt.Host;

/// <summary>
/// <c>mapvolt health</c>: asks <c>/health/live</c> of a server on this machine. The container image uses it for its
/// HEALTHCHECK, because the image has no shell and no curl. It asks for "live", not "ready": a server whose database
/// is away is healthy, and nobody shall restart it.
/// </summary>
internal static class HealthProbe
{
    public static async Task<int> RunAsync(CommandLine line, TextWriter error)
    {
        var colon = line.Listen.LastIndexOf(':');
        var host = line.Listen[..colon];
        // An address that accepts everything is reached through the loopback.
        host = host is "0.0.0.0" or "[::]" or "::" or "*" or "+" ? "127.0.0.1" : host;
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        try
        {
            using var answer = await client.GetAsync(
                new Uri($"http://{host}:{line.Listen[(colon + 1)..]}/health/live")
            );
            if (answer.IsSuccessStatusCode)
            {
                return 0;
            }
            await error.WriteLineAsync($"mapvolt: /health/live answered {(int)answer.StatusCode}.");
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException)
        {
            await error.WriteLineAsync(
                KeyMask.Of($"mapvolt: no answer from {host}:{line.Listen[(colon + 1)..]}. Is the server running?")
            );
        }
        return 1;
    }
}
