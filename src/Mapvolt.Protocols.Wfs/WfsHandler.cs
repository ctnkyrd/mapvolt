using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Protocols.Wfs;

/// <summary>Answers one WFS request. Holds no state but the documents of the active snapshot.</summary>
internal sealed partial class WfsHandler(
    ISnapshotProvider snapshots,
    Func<Snapshot, FeatureReader> featuresOf,
    IProjection projection,
    WfsOptions options,
    ILogger<WfsHandler> logger
)
{
    private const string RetryAfterSeconds = "5";
    private const int Piece = 32 * 1024;
    private const string Offered =
        "This service offers REQUEST=GetCapabilities, REQUEST=DescribeFeatureType and REQUEST=GetFeature.";

    /// <summary>Operations that 09-025r2 defines, by their right spelling. Others are no operation of WFS.</summary>
    private static readonly FrozenDictionary<string, string> _operations = new[]
    {
        "GetCapabilities",
        "DescribeFeatureType",
        "GetFeature",
        "GetPropertyValue",
        "GetFeatureWithLock",
        "LockFeature",
        "Transaction",
        "ListStoredQueries",
        "DescribeStoredQueries",
        "CreateStoredQuery",
        "DropStoredQuery",
    }.ToFrozenDictionary(name => name, name => name, StringComparer.OrdinalIgnoreCase);

    private readonly PerSnapshot<Capabilities> _capabilities = new(snapshot => new Capabilities(snapshot));
    private readonly PerSnapshot<Schemas> _schemas = new(snapshot => new Schemas(snapshot));
    private readonly PerSnapshot<StrongBox<bool>> _isPublic = new(snapshot =>
        new(FeatureTypes.HasPublicType(snapshot))
    );
    private readonly PerSnapshot<MisfitNotes> _misfits = new(_ => new MisfitNotes());
    private readonly GetFeatureReader _reader = new(projection);

    public async Task HandleAsync(HttpContext context)
    {
        try
        {
            var snapshot = snapshots.Current
                ?? throw new MapvoltException(
                    ErrorKind.Busy,
                    "The server is starting and has no active configuration yet. Try again in a few seconds."
                );
            context.Response.Headers["Mapvolt-Revision"] = snapshot.Revision.ToString(CultureInfo.InvariantCulture);
            var client = ReadClient(context, snapshot);
            var parameters = WfsParameters.Read(context.Request.QueryString.Value);
            parameters.Check();
            await (
                ReadOperation(parameters) switch
                {
                    "GetCapabilities" => SendCapabilitiesAsync(context, snapshot, client),
                    "DescribeFeatureType" => SendSchemaAsync(context, snapshot, client, parameters),
                    _ => SendFeaturesAsync(context, snapshot, client, parameters),
                }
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
            await SendErrorAsync(context, e);
        }
    }

    /// <summary>
    /// Who asks, or null for nobody. Refuses who cannot get anything here, whatever the request says. Only the option
    /// of the host and this method give 401 and 403, besides a name that is not public.
    /// </summary>
    private string? ReadClient(HttpContext context, Snapshot snapshot)
    {
        if (snapshot.Clients.Count == 0)
        {
            return null; // no key has a meaning, so a wrong one does no harm either
        }
        string? client;
        try
        {
            client = options.Client(context);
        }
        catch (MapvoltException e) when (e.Kind == ErrorKind.Unauthenticated)
        {
            throw Refused(StatusCodes.Status401Unauthorized, e.Message);
        }
        if (client is null)
        {
            return _isPublic.Get(snapshot).Value
                ? null
                : throw Refused(
                    StatusCodes.Status401Unauthorized,
                    "This service needs an access key. Send it as the password of HTTP Basic or as a Bearer token."
                );
        }
        return snapshot.Clients.Contains(client)
            ? client
            : throw Refused(
                StatusCodes.Status403Forbidden,
                "The access key is valid, but the active configuration does not name its client. "
                    + "Ask the operator of this server."
            );
    }

    /// <summary>OGC 06-121r3 requires a code; NoApplicableCode is the only one that gives no wrong hint.</summary>
    private static WfsException Refused(int status, string text) =>
        new(WfsException.NoApplicableCode, null, text) { Status = status };

    private Task SendCapabilitiesAsync(HttpContext context, Snapshot snapshot, string? client)
    {
        var content = _capabilities.Get(snapshot);
        var head = content.Head(options.PublicAddress(context, snapshot.Server));
        var rest = content.Rest(client, out var isTemporary);
        // QGIS keeps a document without an expiry date for a day, and would show an outage as long. Without
        // public_url the addresses come from the request, so only the client may keep the document. While clients
        // exist, the same address has another document for the next one.
        context.Response.Headers.CacheControl =
            isTemporary || snapshot.Clients.Count > 0 ? "no-store"
            : snapshot.Server.PublicUrl is null ? "private, max-age=60"
            : "max-age=60";
        return SendAsync(context, "text/xml", [head, .. rest]); // OGC 06-121r3, 7.3.5; no charset, as in the WMS
    }

    /// <summary>What the client can correct comes before an outage, which goes away by waiting.</summary>
    private Task SendSchemaAsync(HttpContext context, Snapshot snapshot, string? client, WfsParameters parameters)
    {
        var schemas = _schemas.Get(snapshot);
        var asksForKey = client is null && snapshot.Clients.Count > 0;
        var types = parameters.Optional(WfsParameter.TypeNames) is { } names
            ? FeatureTypes.Read(names, name => schemas.Find(name, client), asksForKey)
            : schemas.TypesFor(client);
        if (parameters.Optional(WfsParameter.OutputFormat) is { } format && !OutputFormats.IsGml(format))
        {
            throw new WfsException(
                WfsException.InvalidParameterValue,
                "outputformat",
                $"OUTPUTFORMAT {RequestText.Quote(format)} is not offered for DescribeFeatureType. "
                    + $"Use {OutputFormats.Gml}, or leave it out."
            );
        }
        if (types.FirstOrDefault(type => !type.IsAvailable) is { } away)
        {
            var name = away.Definition.Name;
            throw new MapvoltException(
                ErrorKind.SourceUnavailable,
                $"Layer {name} cannot be read now, so its columns are not known. "
                    + $"{snapshot.Unavailable.First(layer => layer.Definition.Name == name).Reason} "
                    + "Try again later, or name only other layers in TYPENAMES."
            );
        }
        // No address is inside. While clients exist, the next one may get other types at the same address.
        context.Response.Headers.CacheControl = snapshot.Clients.Count > 0 ? "no-store" : "max-age=60";
        return SendAsync(context, OutputFormats.Gml, schemas.Of(types));
    }

    /// <summary>
    /// The operation, if it is built. The order: service, request, version, then
    /// the options that GetFeature refuses, then what is not built yet. The names that no standard defines
    /// are a wrong value; those that it defines and we lack are an operation that is not supported (09-025r2, 7.5).
    /// </summary>
    private static string ReadOperation(WfsParameters parameters)
    {
        if (
            parameters.Optional(WfsParameter.Service) is { } service
            && !service.Equals("WFS", StringComparison.OrdinalIgnoreCase)
        )
        {
            throw new WfsException(
                WfsException.InvalidParameterValue,
                "service",
                $"SERVICE {RequestText.Quote(service)} is not offered at this address. Use SERVICE=WFS."
            );
        }
        var request = parameters.Optional(WfsParameter.Request)
            ?? throw new WfsException(
                WfsException.MissingParameterValue,
                "request",
                $"REQUEST is missing or empty. {Offered}"
            );
        WfsVersions.Check(parameters);
        if (!_operations.TryGetValue(request, out var operation))
        {
            throw new WfsException(
                WfsException.InvalidParameterValue,
                "request",
                $"REQUEST {RequestText.Quote(request)} is not an operation of WFS. {Offered}"
            );
        }
        if (operation is "GetCapabilities" or "DescribeFeatureType")
        {
            return operation;
        }
        if (operation == "GetFeature")
        {
            return parameters.Refusal is { } refusal ? throw refusal : operation;
        }
        throw new WfsException(
            WfsException.OperationNotSupported,
            operation,
            $"REQUEST={operation} is not supported. {Offered}"
        );
    }

    private async Task SendErrorAsync(HttpContext context, Exception error)
    {
        var id = context.TraceIdentifier;
        var response = context.Response;
        // Everything that the client reads as an internal error is in the log, or its request id leads nowhere.
        if (error is not (WfsException or MapvoltException { Kind: ErrorKind.Busy or ErrorKind.SourceUnavailable }))
        {
            InternalError(error, id);
        }
        else if (error is WfsException { Status: StatusCodes.Status500InternalServerError })
        {
            // The text names layer and key, nothing else of the row; the exception would tell more.
            NotWritten(id, error.Message);
        }
        else if (error.InnerException is { } cause)
        {
            RequestFailed(cause, id, error.Message);
        }
        if (response.HasStarted)
        {
            context.Abort();
            return;
        }

        var (status, code, locator, text) = error switch
        {
            WfsException wfs => (wfs.Status, wfs.Code, wfs.Locator, wfs.Message),
            MapvoltException { Kind: ErrorKind.Busy or ErrorKind.SourceUnavailable } known => (
                StatusCodes.Status503ServiceUnavailable,
                WfsException.NoApplicableCode,
                null,
                known.InnerException is null ? known.Message : $"{known.Message} Request id: {id}"
            ),
            _ => (
                StatusCodes.Status500InternalServerError,
                WfsException.NoApplicableCode,
                null,
                $"Internal error. Request id: {id}"
            ),
        };
        response.StatusCode = status;
        response.Headers.CacheControl = "no-store";
        if (status == StatusCodes.Status503ServiceUnavailable)
        {
            response.Headers.RetryAfter = RetryAfterSeconds;
        }
        try
        {
            await SendAsync(context, "application/xml", [OwsExceptionReport.Write(code, locator, text)]);
        }
        catch (Exception e) when (context.RequestAborted.IsCancellationRequested)
        {
            ClientLeft(e, id);
        }
    }

    /// <summary>Sends pieces of bytes as one body, so that requests can share them.</summary>
    private Task SendAsync(HttpContext context, string contentType, IReadOnlyList<ReadOnlyMemory<byte>> body) =>
        SendAsync(context, contentType, body.Sum(piece => (long)piece.Length), (writer, ct) =>
            CopyAsync(body, writer, ct)
        );

    private async Task SendAsync(
        HttpContext context,
        string contentType,
        long length,
        Func<PipeWriter, CancellationToken, ValueTask> copy
    )
    {
        context.Response.ContentType = contentType;
        context.Response.ContentLength = length;
        if (HttpMethods.IsHead(context.Request.Method))
        {
            return;
        }
        // Our rule replaces that of Kestrel for this body; see PacedWriter for the reasons.
        var kestrel = context.Features.Get<IHttpMinResponseDataRateFeature>();
        var rate = kestrel?.MinDataRate;
        if (kestrel is not null)
        {
            kestrel.MinDataRate = null;
        }
        try
        {
            var writer = new PacedWriter(context.Response.BodyWriter, options.SlowClients, () =>
            {
                ClientTooSlow(context.TraceIdentifier);
                context.Abort();
            });
            await copy(writer, context.RequestAborted);
        }
        finally
        {
            if (kestrel is not null)
            {
                kestrel.MinDataRate = rate;
            }
        }
    }

    /// <summary>Sends after every 32 KB, not after every piece, because a layer with few columns is small.</summary>
    private static async ValueTask CopyAsync(
        IReadOnlyList<ReadOnlyMemory<byte>> body,
        PipeWriter writer,
        CancellationToken ct
    )
    {
        var waiting = 0;
        foreach (var piece in body)
        {
            var rest = piece;
            while (!rest.IsEmpty)
            {
                var part = rest[..Math.Min(Piece - waiting, rest.Length)];
                writer.Write(part.Span);
                rest = rest[part.Length..];
                waiting += part.Length;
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

    [LoggerMessage(LogLevel.Debug, "WFS request {RequestId}: the client left before the answer was complete.")]
    private partial void ClientLeft(Exception exception, string requestId);

    [LoggerMessage(
        LogLevel.Information,
        "WFS request {RequestId}: the client took the answer too slowly and was disconnected."
    )]
    private partial void ClientTooSlow(string requestId);

    [LoggerMessage(LogLevel.Warning, "WFS request {RequestId} ended with an error of the server or its source: {Text}")]
    private partial void RequestFailed(Exception exception, string requestId, string text);

    [LoggerMessage(LogLevel.Warning, "WFS request {RequestId} could not be answered: {Text}")]
    private partial void NotWritten(string requestId, string text);

    [LoggerMessage(LogLevel.Error, "WFS request {RequestId} failed with an internal error.")]
    private partial void InternalError(Exception exception, string requestId);
}
