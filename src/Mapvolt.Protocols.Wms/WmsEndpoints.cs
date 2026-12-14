using System.Collections.Immutable;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Protocols.Wms;

/// <summary>What the host decides for the WMS.</summary>
public sealed class WmsOptions
{
    /// <summary>
    /// The largest width and height of a picture in pixels, announced in Capabilities and enforced by GetMap.
    /// Must give the same number for the same snapshot every time.
    /// </summary>
    public required Func<Snapshot, int> PictureSide { get; init; }

    /// <summary>The address that clients use for this server, without a slash at the end.</summary>
    public Func<HttpContext, ServerSettings, string> PublicAddress { get; init; } = Wms.PublicAddress.Of;

    /// <summary>
    /// The name of the client that the host found for this request. Null: the request names nobody. Throws
    /// <see cref="ErrorKind.Unauthenticated"/> if the request has a key that is not valid. Asked once for a request, and only
    /// if its snapshot has clients.
    /// </summary>
    public Func<HttpContext, string?> Client { get; init; } = _ => null;

    /// <summary>Not a setting of the server. Tests use shorter times.</summary>
    internal SlowClientRule SlowClients { get; init; } = SlowClientRule.Default;
}

public static class WmsEndpoints
{
    /// <summary>
    /// Adds GET and HEAD on <c>/wms</c>. Needs <see cref="ISnapshotProvider"/> and <see cref="IMapRenderer"/> as singletons in the services, and fails at start if one is missing.
    /// </summary>
    public static IEndpointConventionBuilder MapWms(this IEndpointRouteBuilder endpoints, WmsOptions options)
    {
        var services = endpoints.ServiceProvider;
        var handler = new WmsHandler(
            services.GetRequiredService<ISnapshotProvider>(),
            services.GetRequiredService<IMapRenderer>(),
            options,
            services.GetRequiredService<ILogger<WmsHandler>>()
        );
        return endpoints
            .MapMethods("/wms", [HttpMethods.Get, HttpMethods.Head], handler.HandleAsync)
            .WithMetadata(new AsksRights());
    }
}
