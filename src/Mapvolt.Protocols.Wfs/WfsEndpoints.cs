using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Protocols.Wfs;

/// <summary>What the host decides for the WFS.</summary>
public sealed class WfsOptions
{
    /// <summary>The address that clients use for this server, without a slash at the end.</summary>
    public required Func<HttpContext, ServerSettings, string> PublicAddress { get; init; }

    /// <summary>
    /// The name of the client that the host found for this request. Null: the request names nobody. Throws
    /// <see cref="ErrorKind.Unauthenticated"/> if the request has a key that is not valid. Asked once for a request, and only
    /// if its snapshot has clients.
    /// </summary>
    public Func<HttpContext, string?> Client { get; init; } = _ => null;

    /// <summary>
    /// The reader for the configuration of this snapshot, asked once for each GetFeature. Null: the
    /// <see cref="FeatureReader"/> of the services, for a server with one configuration.
    /// </summary>
    public Func<Snapshot, FeatureReader>? Features { get; init; }

    /// <summary>Not a setting of the server. Tests use shorter times.</summary>
    internal SlowClientRule SlowClients { get; init; } = SlowClientRule.Default;
}

public static class WfsEndpoints
{
    /// <summary>
    /// Adds GET and HEAD on <c>/wfs</c>. Needs <see cref="ISnapshotProvider"/> and <see cref="IProjection"/> as
    /// singletons, and <see cref="FeatureReader"/> if <see cref="WfsOptions.Features"/> is null. Fails at start if one
    /// is missing.
    /// </summary>
    public static IEndpointConventionBuilder MapWfs(this IEndpointRouteBuilder endpoints, WfsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var services = endpoints.ServiceProvider;
        var featuresOf = options.Features;
        if (featuresOf is null)
        {
            var only = services.GetRequiredService<FeatureReader>();
            featuresOf = _ => only;
        }
        var handler = new WfsHandler(
            services.GetRequiredService<ISnapshotProvider>(),
            featuresOf,
            services.GetRequiredService<IProjection>(),
            options,
            services.GetRequiredService<ILogger<WfsHandler>>()
        );
        return endpoints
            .MapMethods("/wfs", [HttpMethods.Get, HttpMethods.Head], handler.HandleAsync)
            .WithMetadata(new AsksRights());
    }
}
