using System.Net;
using System.Security.Cryptography;
using System.Text;
using Mapvolt.Core;
using Mapvolt.Protocols.Wms;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Mapvolt.Host;

/// <summary>
/// The page at <c>/</c>: plain HTML, no script and no external file. What it says comes from the document, so every
/// name is escaped, and the policy allows nothing but its own style.
/// </summary>
internal static class StartPage
{
    private const int MostLayersShown = 100;

    private const string Style =
        "body{font:16px/1.5 system-ui,sans-serif;max-width:46rem;margin:2rem auto;padding:0 1rem;color:#222}"
        + "code,pre{font-family:ui-monospace,monospace;background:#f2f2f2;padding:.1rem .3rem}"
        + "pre{padding:.7rem;overflow-x:auto}h1{font-size:1.6rem}h2{font-size:1.1rem;margin-top:1.6rem}";

    // The policy lists the hash of the one style block. Nothing else may load or run.
    private static readonly string Policy =
        $"default-src 'none'; style-src 'sha256-{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(Style)))}'; "
        + "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    /// <param name="active">The state of the active configuration, asked once for each request.</param>
    public static void Map(IEndpointRouteBuilder routes, Func<ServerState> active, string version, bool hasDocument)
    {
        routes
            .MapMethods("/", [HttpMethods.Get, HttpMethods.Head], async context =>
            {
                var response = context.Response;
                response.ContentType = "text/html; charset=utf-8";
                response.Headers.CacheControl = "no-store";
                response.Headers.ContentSecurityPolicy = Policy;
                response.Headers.XContentTypeOptions = "nosniff";
                response.Headers["Referrer-Policy"] = "no-referrer";
                var page = Encoding.UTF8.GetBytes(Write(context, active(), version, hasDocument));
                response.ContentLength = page.Length;
                if (!HttpMethods.IsHead(context.Request.Method))
                {
                    await response.Body.WriteAsync(page, context.RequestAborted);
                }
            })
            .WithMetadata(new ReadsNoKey());
    }

    private static string Write(HttpContext context, ServerState state, string version, bool hasDocument)
    {
        var snapshot = state.Current;
        var listening = context
            .RequestServices.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()
            ?.Addresses.Order(StringComparer.Ordinal)
            .ToList()
            ?? [];
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\">");
        html.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        html.Append("<title>").Append(Encode(snapshot?.Server.Title ?? "Mapvolt")).Append("</title>");
        html.Append("<style>").Append(Style).Append("</style></head><body>");
        html.Append("<h1>").Append(Encode(snapshot?.Server.Title ?? "Mapvolt")).Append("</h1>");
        html.Append("<p>Mapvolt ")
            .Append(Encode(version))
            .Append(", state: <strong>")
            .Append(state.Status)
            .Append("</strong>.</p>");

        if (state.IsUnreadable)
        {
            html.Append(
                "<p>The active revision cannot be read, so this server serves no layers. The log of the server says why.</p>"
            );
        }
        else if (snapshot is null)
        {
            html.Append(
                "<p>The server is starting. The configuration is not loaded yet. Reload this page in a few seconds.</p>"
            );
        }
        else if (snapshot.Layers.Count + snapshot.Unavailable.Length > 0)
        {
            Layers(html, snapshot);
        }
        else if (snapshot.Revision > 0)
        {
            html.Append("<p>Revision ").Append(snapshot.Revision).Append(" has no layers.</p>");
        }
        else
        {
            Start(html, hasDocument);
        }

        html.Append("<h2>Listening on</h2><ul>");
        foreach (var address in listening)
        {
            html.Append("<li><code>").Append(Encode(address)).Append("</code></li>");
        }
        html.Append("</ul>");

        if (snapshot is not null)
        {
            var address = PublicAddress.Of(context, snapshot.Server);
            html.Append(
                "<h2>Capabilities</h2><p>WMS 1.3.0 and 1.1.1, for clients such as QGIS, OpenLayers and Leaflet:</p><ul><li><code>"
            );
            html.Append(Encode($"{address}/wms?SERVICE=WMS&REQUEST=GetCapabilities")).Append("</code></li></ul>");
            html.Append("<p>WFS 2.0.0, for clients such as QGIS, GDAL and OpenLayers:</p><ul><li><code>");
            html.Append(Encode($"{address}/wfs?SERVICE=WFS&REQUEST=GetCapabilities")).Append("</code></li></ul>");
        }
        html.Append("<h2>Health</h2><ul><li><code>/health/live</code></li><li><code>/health/ready</code></li></ul>");
        html.Append("</body></html>");
        return html.ToString();
    }

    private static void Layers(StringBuilder html, Snapshot snapshot)
    {
        // The order of the document, as in Capabilities.
        var all = snapshot.InOrder.Select(layer => (layer.Definition, Off: false)).ToList();
        foreach (var layer in snapshot.Unavailable)
        {
            all.Insert(layer.Index, (layer.Definition, Off: true));
        }
        // The page is the view of everybody: a layer that only a client may see is not named and not counted.
        var shown =
            snapshot.Clients.Count == 0
                ? all
                : all.Where(l => l.Definition.Access.GetValueOrDefault(LayerDefinition.Public) != LayerRights.None)
                    .ToList();
        if (shown.Count == 0)
        {
            html.Append("<h2>Layers</h2><p>Every layer of this server needs a key.</p>");
            return;
        }

        html.Append("<h2>Layers</h2><p>")
            .Append(shown.Count)
            .Append(shown.Count == 1 ? " layer" : " layers")
            .Append(", revision ")
            .Append(snapshot.Revision)
            .Append(".</p><ul>");
        foreach (var (definition, off) in shown.Take(MostLayersShown))
        {
            html.Append("<li><code>").Append(Encode(definition.Name)).Append("</code>");
            html.Append(off ? " (cannot be drawn now)</li>" : "</li>");
        }
        if (shown.Count > MostLayersShown)
        {
            html.Append("<li>and ").Append(shown.Count - MostLayersShown).Append(" more</li>");
        }
        html.Append("</ul>");
    }

    private static void Start(StringBuilder html, bool hasDocument)
    {
        html.Append("<h2>No layers yet</h2>");
        if (hasDocument)
        {
            html.Append(
                "<p>The configuration document has no layers. If <code>mapvolt init</code> wrote it, its comments say why and what to do. After a change, restart the server.</p>"
            );
            return;
        }

        const string Nothing = "<p>This server has no configuration document, so it publishes nothing. ";
        const string Export = "export CITY_DB=\"Host=...;Port=5432;Database=...;Username=...;Password=...\"";
        const string ReadIt = "</pre><p>Read the file: without <code>clients</code> every layer in it is public. ";
        const string Init = "init --source env:CITY_DB";
        html.Append(Nothing);
        if (ProgramName.IsInContainer)
        {
            html.Append(
                "Start the container again with the connection of a database user that can only read what may be public, and with a volume for the data directory. Then let mapvolt write a draft:</p><pre>"
            );
            Lines(
                html,
                Export,
                "docker rm -f <container>",
                "docker run -d --name mapvolt --memory 1g --stop-timeout 15 -p 127.0.0.1:8080:8080 -e CITY_DB -v mapvolt-data:/var/lib/mapvolt <image>",
                $"{ProgramName.OnPage(Init)} > mapvolt.yaml"
            );
            html.Append(ReadIt).Append("Then make it the active revision:</p><pre>");
            Lines(html, $"{ProgramName.OnPage("apply -", readsInput: true)} < mapvolt.yaml");
            html.Append(
                "</pre><p>In <code>CITY_DB</code>, <code>localhost</code> is the container itself: use the address of the database.</p>"
            );
            return;
        }

        html.Append(
            "Let mapvolt write a draft from your database, with a database user that can only read what may be public:</p><pre>"
        );
        Lines(html, Export, ProgramName.OnPage($"{Init} --output mapvolt.yaml"));
        html.Append(ReadIt)
            .Append(
                "This server reads <code>env:CITY_DB</code> from its own environment. If it was started without <code>CITY_DB</code>, stop it and start it again in the terminal where you set it. Then make the file the active revision, from another terminal:</p><pre>"
            );
        Lines(html, ProgramName.OnPage("apply mapvolt.yaml"));
        html.Append(
            "</pre><p>If the server was started with <code>--data-dir</code> or <code>MAPVOLT_DATA_DIR</code>, give <code>apply</code> the same folder with <code>--data-dir</code>.</p>"
        );
    }

    /// <summary>Lines of a block, ready to copy.</summary>
    private static void Lines(StringBuilder html, params string[] lines) =>
        html.Append(Encode(string.Join('\n', lines)));

    private static string Encode(string text) => WebUtility.HtmlEncode(text);
}
