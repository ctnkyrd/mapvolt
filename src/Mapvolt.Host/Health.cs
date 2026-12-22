using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Mapvolt.Host;

/// <summary>Section 1.4: <c>/health/live</c> and <c>/health/ready</c>.</summary>
internal static class Health
{
    public static void Map(IEndpointRouteBuilder routes, ServerState state) => Map(routes, () => state);

    /// <param name="active">The state of the active configuration, asked once for each request.</param>
    public static void Map(IEndpointRouteBuilder routes, Func<ServerState> active)
    {
        // The process answers. Nobody shall restart a server because its database is away.
        routes
            .MapMethods("/health/live", [HttpMethods.Get, HttpMethods.Head], context =>
                Send(context, 200, "live", [], 0)
            )
            .WithMetadata(new ReadsNoKey());
        routes
            .MapMethods("/health/ready", [HttpMethods.Get, HttpMethods.Head], context =>
            {
                var state = active();
                // While clients exist, or may exist (no snapshot yet and a file of keys), the state alone is shown: names and counts of sources and layers go to the log.
                var onlyState = state.Current is null ? state.Keys is not null : state.Current.Clients.Count > 0;
                return Send(
                    context,
                    state.IsReady ? 200 : 503,
                    state.Status,
                    onlyState ? [] : state.DownSources,
                    onlyState ? 0 : state.UnavailableLayers
                );
            })
            .WithMetadata(new ReadsNoKey());
    }

    private static Task Send(HttpContext context, int status, string text, string[] down, int unavailable)
    {
        var response = context.Response;
        response.StatusCode = status;
        response.Headers.CacheControl = "no-store";
        response.ContentType = "application/json";
        // The names are those of the document. Nothing of a connection is known here.
        var sources = down.Length == 0 ? "" : $",\"sources\":{JsonSerializer.Serialize(down)}";
        var layers = unavailable == 0 ? "" : $",\"unavailable_layers\":{unavailable}";
        var body = $$"""{"status":"{{text}}"{{sources}}{{layers}}}""";
        var bytes = Encoding.UTF8.GetBytes(body);
        response.ContentLength = bytes.Length;
        return HttpMethods.IsHead(context.Request.Method)
            ? Task.CompletedTask
            : response.Body.WriteAsync(bytes).AsTask();
    }
}
