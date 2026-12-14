using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>
/// Says once a minute, and when the server stops, how many maps were refused and why. Writes nothing when none was.
/// </summary>
internal sealed class BusyLog(Func<string?> takeReport, ILogger<BusyLog> logger, TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var minute = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        try
        {
            while (await minute.WaitForNextTickAsync(stoppingToken))
            {
                Write();
            }
        }
        finally
        {
            Write(); // the minute that is not over
        }
    }

    private void Write()
    {
        if (takeReport() is { } report)
        {
            logger.LogWarning("{Report}", report);
        }
    }
}
