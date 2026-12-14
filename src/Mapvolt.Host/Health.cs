using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Mapvolt.Host;

/// <summary>Section 1.4: <c>/health/live</c> and <c>/health/ready</c>.</summary>
internal static class Health
{
    public static void Map(IEndpointRouteBuilder routes, ServerState state)
    {
        // The process answers. Nobody shall restart a server because its database is away.
        routes.MapMethods("/health/live", [HttpMethods.Get, HttpMethods.Head], context =>
            Send(context, 200, "live", [])
        );
        routes.MapMethods("/health/ready", [HttpMethods.Get, HttpMethods.Head], context =>
            Send(context, state.IsReady ? 200 : 503, state.Status, state.DownSources)
        );
    }

    private static Task Send(HttpContext context, int status, string text, string[] down)
    {
        var response = context.Response;
        response.StatusCode = status;
        response.Headers.CacheControl = "no-store";
        response.ContentType = "application/json";
        // The names are those of the document. Nothing of a connection is known here.
        var body =
            down.Length == 0
                ? $$"""{"status":"{{text}}"}"""
                : $$"""{"status":"{{text}}","sources":{{JsonSerializer.Serialize(down)}}}""";
        var bytes = Encoding.UTF8.GetBytes(body);
        response.ContentLength = bytes.Length;
        return HttpMethods.IsHead(context.Request.Method)
            ? Task.CompletedTask
            : response.Body.WriteAsync(bytes).AsTask();
    }
}
