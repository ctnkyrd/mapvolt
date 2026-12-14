using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Mapvolt.Protocols.Wfs;

/// <summary>What the host decides for the WFS.</summary>
public sealed class WfsOptions
{
    /// <summary>The address that clients use for this server, without a slash at the end.</summary>
    public required Func<HttpContext, ServerSettings, string> PublicAddress { get; init; }

    /// <summary>Not a setting of the server. Tests use shorter times.</summary>
    internal SlowClientRule SlowClients { get; init; } = SlowClientRule.Default;
}

public static class WfsEndpoints
{
    /// <summary>Adds GET and HEAD on <c>/wfs</c>. Needs <see cref="ISnapshotProvider"/> as a singleton.</summary>
    public static IEndpointConventionBuilder MapWfs(this IEndpointRouteBuilder endpoints, WfsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return endpoints.MapMethods("/wfs", [HttpMethods.Get, HttpMethods.Head], NotBuiltYet);
    }

    private static Task NotBuiltYet(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status501NotImplemented;
        return Task.CompletedTask;
    }
}
