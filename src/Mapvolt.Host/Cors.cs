using Mapvolt.Core;
using Microsoft.AspNetCore.Http;

namespace Mapvolt.Host;

/// <summary>
/// <c>server.cors</c>: the origins that may read answers in a browser. Origins are compared exactly as configured, or
/// every origin is allowed with <c>*</c>. A few lines are clearer here than the framework's policy objects, and
/// <c>Vary</c> is under our control.
/// </summary>
internal static class Cors
{
    private const string Methods = "GET, HEAD, POST, OPTIONS";
    private const string Exposed = "Server-Timing, Mapvolt-Path, Mapvolt-Revision";
    private const int LongestRequestedHeaders = 1024;

    public static RequestDelegate Wrap(RequestDelegate next, Func<ServerSettings> server) =>
        async context =>
        {
            var allowed = server().Cors;
            if (allowed.IsDefaultOrEmpty)
            {
                await next(context);
                return;
            }

            var headers = context.Response.Headers;
            var any = allowed.Contains("*", StringComparer.Ordinal);
            if (!any)
            {
                // A cache must not give the answer for one origin to another, nor one without CORS to an allowed origin.
                headers.Append("Vary", "Origin");
            }
            var origin = context.Request.Headers.Origin.ToString();
            // With a star also without an origin: a cache may give the answer for QGIS to a page in a browser.
            var granted = any || (origin.Length > 0 && allowed.Contains(origin, StringComparer.Ordinal));
            if (granted)
            {
                headers.AccessControlAllowOrigin = any ? "*" : origin;
                headers.AccessControlExposeHeaders = Exposed;
            }

            var preflight =
                HttpMethods.IsOptions(context.Request.Method)
                && context.Request.Headers.ContainsKey("Access-Control-Request-Method");
            if (!preflight)
            {
                await next(context);
                return;
            }

            // Answered here, whether the origin is allowed or not: without the headers the browser refuses by itself.
            if (granted)
            {
                headers.AccessControlAllowMethods = Methods;
                if (RequestedHeaders(context) is { } requested)
                {
                    headers.AccessControlAllowHeaders = requested;
                    headers.Append("Vary", "Access-Control-Request-Headers");
                }
                headers.AccessControlMaxAge = "600";
            }
            headers.Append("Vary", "Access-Control-Request-Method");
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        };

    /// <summary>Only plain header names are repeated, so that nothing else can enter the answer.</summary>
    private static string? RequestedHeaders(HttpContext context)
    {
        var text = context.Request.Headers["Access-Control-Request-Headers"].ToString();
        return
            text.Length is > 0 and <= LongestRequestedHeaders
            && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or ',' or ' ')
            ? text
            : null;
    }
}
