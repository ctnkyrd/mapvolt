using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Protocols.Wms;

/// <summary>Answers one WMS request. Holds no state but what it has worked out for the active snapshot.</summary>
internal sealed partial class WmsHandler
{
    private const string RetryAfterSeconds = "5";
    private const int Piece = 32 * 1024;

    private readonly ISnapshotProvider _snapshots;
    private readonly IMapRenderer _renderer;
    private readonly WmsOptions _options;
    private readonly ILogger _logger;
    private readonly GetMapReader _reader;
    private readonly PerSnapshot<Capabilities> _capabilities;
    private readonly PerSnapshot<StrongBox<bool>> _isPublic = new(snapshot => new(snapshot.HasPublicLayer()));

    public WmsHandler(
        ISnapshotProvider snapshots,
        IMapRenderer renderer,
        WmsOptions options,
        ILogger<WmsHandler> logger
    )
    {
        _snapshots = snapshots;
        _renderer = renderer;
        _options = options;
        _logger = logger;
        _reader = new GetMapReader();
        _capabilities = new(snapshot => new Capabilities(snapshot, options.PictureSide(snapshot)));
    }

    public async Task HandleAsync(HttpContext context)
    {
        var started = Stopwatch.GetTimestamp();
        var parameters = WmsParameters.Read(context.Request.QueryString.Value);
        try
        {
            var snapshot = _snapshots.Current
                ?? throw new MapvoltException(
                    ErrorKind.Busy,
                    "The server is starting and has no active configuration yet. Try again in a few seconds."
                );
            context.Response.Headers["Mapvolt-Revision"] = snapshot.Revision.ToString(CultureInfo.InvariantCulture);
            var client = ReadClient(context, snapshot);
            parameters.Check();
            await (
                ReadOperation(parameters) == Operation.GetMap
                    ? SendMapAsync(context, snapshot, client, parameters, started)
                    : SendCapabilitiesAsync(context, snapshot, client, parameters, started)
            );
        }
        catch (Exception e) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client left. Nobody reads the answer, and nothing is wrong with the server.
            ClientLeft(e, context.TraceIdentifier);
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
            }
        }
        catch (Exception e)
        {
            await SendErrorAsync(context, parameters.ErrorForm, e);
        }
    }

    /// <summary>Who asks, or null for nobody. Refuses who cannot get anything here, whatever the request says.</summary>
    private string? ReadClient(HttpContext context, Snapshot snapshot)
    {
        if (snapshot.Clients.Count == 0)
        {
            return null; // no key has a meaning, so a wrong one does no harm either
        }
        var client = _options.Client(context);
        if (client is null)
        {
            return _isPublic.Get(snapshot).Value
                ? null
                : throw new MapvoltException(
                    ErrorKind.Unauthenticated,
                    "This service needs an access key. Send it as the password of HTTP Basic or as a Bearer token."
                );
        }
        return snapshot.Clients.Contains(client)
            ? client
            : throw new MapvoltException(
                ErrorKind.Forbidden,
                "The access key is valid, but the active configuration does not name its client. "
                    + "Ask the operator of this server."
            );
    }

    private enum Operation
    {
        GetCapabilities,
        GetMap,
    }

    private static Operation ReadOperation(WmsParameters parameters)
    {
        if (
            parameters.Optional(WmsParameter.Service) is { } service
            && !service.Equals("WMS", StringComparison.OrdinalIgnoreCase)
        )
        {
            throw new MapvoltException(
                ErrorKind.InvalidParameter,
                $"SERVICE {RequestText.Quote(service)} is not offered at this address. Use SERVICE=WMS."
            );
        }
        const string Offered = "This service offers REQUEST=GetCapabilities and REQUEST=GetMap.";
        return parameters.Optional(WmsParameter.Request) switch
        {
            null => throw new MapvoltException(
                ErrorKind.UnsupportedOperation,
                $"REQUEST is missing or empty. {Offered}"
            ),
            var r when r.Equals("GetMap", StringComparison.OrdinalIgnoreCase) => Operation.GetMap,
            var r when r.Equals("GetCapabilities", StringComparison.OrdinalIgnoreCase) => Operation.GetCapabilities,
            // The name in WMS 1.0.0, which later servers shall accept (OGC 01-068r3, 7.1.3.3).
            var r when r.Equals("capabilities", StringComparison.OrdinalIgnoreCase) => Operation.GetCapabilities,
            var r => throw new MapvoltException(
                ErrorKind.UnsupportedOperation,
                $"REQUEST {RequestText.Quote(r)} is not supported. {Offered}"
            ),
        };
    }

    private async Task SendMapAsync(
        HttpContext context,
        Snapshot snapshot,
        string? client,
        WmsParameters parameters,
        long started
    )
    {
        var request = _reader.Read(parameters, snapshot, _options.PictureSide(snapshot), client);
        var parsed = Stopwatch.GetElapsedTime(started);

        using var map = await _renderer.RenderAsync(snapshot, request, context.RequestAborted);

        var response = context.Response;
        response.ContentType = map.ContentType;
        response.ContentLength = map.Length;
        response.Headers["Mapvolt-Path"] = "live";
        // Last, the rows read from the database, to compare with limits.live_rows. A row that no rule draws is not read.
        response.Headers["Server-Timing"] = string.Create(
            CultureInfo.InvariantCulture,
            $"{ServerTiming(parsed, map.Timings)}, rows;desc=\"{map.FeatureCount}\""
        );
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await SendBodyAsync(context, body => map.CopyToAsync(body, context.RequestAborted));
        }
    }

    /// <summary>
    /// The version is negotiated, see <see cref="WmsVersions.Negotiate"/>. VERSION wins over WMTVER (OGC 01-068r3,
    /// 7.1.3.1). There is no updateSequence in the document, so a client that sends one gets the document too
    /// (OGC 06-042, 7.2.3.5, table 4).
    /// </summary>
    private Task SendCapabilitiesAsync(
        HttpContext context,
        Snapshot snapshot,
        string? client,
        WmsParameters parameters,
        long started
    )
    {
        var version = WmsVersions.Negotiate(
            parameters.Optional(WmsParameter.Version) ?? parameters.Optional(WmsParameter.WmtVer)
        );
        var address = _options.PublicAddress(context, snapshot.Server);
        var document = _capabilities.Get(snapshot).Write(address, version, client, out var isTemporary);
        if (snapshot.Clients.Count == 0)
        {
            // With clients the time would tell how many layers this one may not see.
            context.Response.Headers["Server-Timing"] = ServerTiming(Stopwatch.GetElapsedTime(started), []);
        }
        // QGIS keeps a document without an expiry date for a day, and would show an outage as long. Without
        // public_url the addresses come from the request, so only the client may keep the document. While clients
        // exist, the same address has another document for the next one.
        context.Response.Headers.CacheControl =
            isTemporary || snapshot.Clients.Count > 0 ? "no-store"
            : snapshot.Server.PublicUrl is null ? "private, max-age=60"
            : "max-age=60";
        // 1.3.0 is always text/xml (OGC 06-042, 7.2.3.1). 1.1.1 has its own type, and text/xml for who asks for it.
        var plain =
            version == WmsVersion.V130
            || Capabilities111.PlainXml.Equals(
                parameters.Optional(WmsParameter.Format),
                StringComparison.OrdinalIgnoreCase
            );
        return SendAsync(context, plain ? Capabilities111.PlainXml : Capabilities111.ContentType, document);
    }

    private async Task SendErrorAsync(HttpContext context, WmsVersion form, Exception error)
    {
        var id = context.TraceIdentifier;
        var known = error as MapvoltException;
        if (known is null)
        {
            InternalError(error, id);
        }
        else if (known.InnerException is { } cause)
        {
            RequestFailed(cause, known.Kind, id, known.Message);
        }

        var response = context.Response;
        if (response.HasStarted)
        {
            // Part of a picture is on its way. Cutting the connection is the only honest answer.
            context.Abort();
            return;
        }
        response.StatusCode = known?.Kind switch
        {
            null => StatusCodes.Status500InternalServerError,
            ErrorKind.Busy or ErrorKind.SourceUnavailable => StatusCodes.Status503ServiceUnavailable,
            // Clients ask their user for a key only after this status.
            ErrorKind.Unauthenticated => StatusCodes.Status401Unauthorized,
            ErrorKind.Forbidden => StatusCodes.Status403Forbidden,
            // Looks wrong, but QGIS shows our text only for a status without an error (design, section 3).
            _ => StatusCodes.Status200OK,
        };
        response.Headers.Remove("Server-Timing");
        response.Headers.Remove("Mapvolt-Path");
        response.Headers.CacheControl = "no-store";
        if (response.StatusCode == StatusCodes.Status503ServiceUnavailable)
        {
            response.Headers.RetryAfter = RetryAfterSeconds;
        }

        var text = known switch
        {
            null => $"Internal error. Request id: {id}",
            { InnerException: not null } => $"{known.Message} Request id: {id}",
            _ => known.Message,
        };
        var code = known is null ? null : ServiceExceptionReport.Code(known.Kind, form);
        try
        {
            await SendAsync(
                context,
                ServiceExceptionReport.ContentType(form),
                [ServiceExceptionReport.Write(form, code, text)]
            );
        }
        catch (Exception e) when (context.RequestAborted.IsCancellationRequested)
        {
            ClientLeft(e, id);
        }
    }

    /// <summary>Sends many pieces as one body, so that shared bytes need no copy of their own.</summary>
    private async Task SendAsync(HttpContext context, string contentType, List<ReadOnlyMemory<byte>> body)
    {
        context.Response.ContentType = contentType;
        context.Response.ContentLength = body.Sum(part => (long)part.Length);
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await SendBodyAsync(context, writer => CopyAsync(body, writer, context.RequestAborted));
        }
    }

    /// <summary>Flushes after each <see cref="Piece"/>, however short the parts are.</summary>
    private static async ValueTask CopyAsync(List<ReadOnlyMemory<byte>> body, PipeWriter writer, CancellationToken ct)
    {
        var waiting = 0;
        foreach (var part in body)
        {
            for (var rest = part; !rest.IsEmpty; )
            {
                var piece = rest[..Math.Min(Piece - waiting, rest.Length)];
                writer.Write(piece.Span);
                rest = rest[piece.Length..];
                waiting += piece.Length;
                if (waiting == Piece)
                {
                    if ((await writer.FlushAsync(ct)).IsCompleted)
                    {
                        return; // the client is gone
                    }
                    waiting = 0;
                }
            }
        }
        await writer.FlushAsync(ct);
    }

    /// <summary>Sends a body and disconnects a client that takes it too slowly. Returns in that case too.</summary>
    private async Task SendBodyAsync(HttpContext context, Func<PipeWriter, ValueTask> copy)
    {
        // Our rule replaces that of Kestrel for this body; see PacedWriter for the reasons.
        var kestrel = context.Features.Get<IHttpMinResponseDataRateFeature>();
        var rate = kestrel?.MinDataRate;
        if (kestrel is not null)
        {
            kestrel.MinDataRate = null;
        }
        try
        {
            var writer = new PacedWriter(context.Response.BodyWriter, _options.SlowClients, () =>
            {
                ClientTooSlow(context.TraceIdentifier);
                context.Abort();
            });
            await copy(writer);
        }
        finally
        {
            if (kestrel is not null)
            {
                kestrel.MinDataRate = rate;
            }
        }
    }

    /// <summary>W3C Server Timing: a list of <c>name;dur=milliseconds</c>.</summary>
    private static string ServerTiming(TimeSpan parsed, ImmutableArray<(string Stage, double Milliseconds)> stages)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"parse;dur={parsed.TotalMilliseconds:0.###}");
        foreach (var (stage, milliseconds) in stages)
        {
            text.Append(CultureInfo.InvariantCulture, $", {stage};dur={milliseconds:0.###}");
        }
        return text.ToString();
    }

    [LoggerMessage(LogLevel.Debug, "WMS request {RequestId}: the client left before the answer was complete.")]
    private partial void ClientLeft(Exception exception, string requestId);

    [LoggerMessage(
        LogLevel.Information,
        "WMS request {RequestId}: the client took the answer too slowly and was disconnected."
    )]
    private partial void ClientTooSlow(string requestId);

    [LoggerMessage(LogLevel.Warning, "WMS request {RequestId} ended with {Kind}: {Text}")]
    private partial void RequestFailed(Exception exception, ErrorKind kind, string requestId, string text);

    [LoggerMessage(LogLevel.Error, "WMS request {RequestId} failed with an internal error.")]
    private partial void InternalError(Exception exception, string requestId);
}
