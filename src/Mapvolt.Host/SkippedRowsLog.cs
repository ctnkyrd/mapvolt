using System.Collections.Concurrent;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host;

/// <summary>
/// Writes one line when a map has rows that could not be drawn, so that an operator learns about bad data. At most
/// one line per layer and minute, because a busy map server would otherwise write one for every tile.
/// </summary>
internal sealed partial class SkippedRowsLog(IMapRenderer inner, ILogger<SkippedRowsLog> logger, TimeProvider time)
    : IMapRenderer
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, long> _lastWritten = new(StringComparer.Ordinal);

    public async ValueTask<MapResult> RenderAsync(Snapshot snapshot, MapRequest request, CancellationToken ct)
    {
        var result = await inner.RenderAsync(snapshot, request, ct).ConfigureAwait(false);
        foreach (var (layer, rows) in result.SkippedRows)
        {
            if (rows > 0 && Due(layer))
            {
                Skipped(layer, rows == 1 ? "1 row" : $"{rows} rows");
            }
        }
        return result;
    }

    private bool Due(string layer)
    {
        var now = time.GetTimestamp();
        while (true)
        {
            if (!_lastWritten.TryGetValue(layer, out var last))
            {
                if (_lastWritten.TryAdd(layer, now))
                {
                    return true;
                }
                continue;
            }
            if (time.GetElapsedTime(last, now) < Interval)
            {
                return false;
            }
            if (_lastWritten.TryUpdate(layer, now, last))
            {
                return true;
            }
        }
    }

    [LoggerMessage(
        LogLevel.Warning,
        "Layer {Layer}: {Rows} could not be drawn and are missing on the map. Check the geometry of these rows in the table."
    )]
    private partial void Skipped(string layer, string rows);
}
